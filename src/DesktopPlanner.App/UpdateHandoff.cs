using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Windows;
using DesktopPlanner.Infrastructure;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DesktopPlanner.App;

internal static class UpdateHandoff
{
    internal const string Mode = "--apply-update";
    internal const string CleanupMode = "--cleanup-update";
    internal const string InstanceMutex = @"Local\DesktopPlanner.Foundation";
    private const string UpdateMutex = @"Local\DesktopPlanner.Update";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{22D96EC1-E9A3-4B38-A60E-FB562BC5DF38}_is1";
    private const string AppName = "DesktopPlanner.App.exe";
    private const string HelperName = "DesktopPlanner.Update.exe";

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    internal static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting(UpdateMutex, out var mutex)) return false;
        mutex.Dispose();
        return true;
    }

    internal static string RequireInstalledExecutable(string? executable)
    {
        using var entry = Registry.CurrentUser.OpenSubKey(UninstallKey);
        var directory = entry?.GetValue("InstallLocation") as string;
        if (executable is null || string.IsNullOrEmpty(directory)
            || !string.Equals(Path.GetFullPath(Path.Combine(directory, AppName)), executable, StringComparison.OrdinalIgnoreCase))
            throw new UpdateException("Обновление из трея доступно для DesktopPlanner, установленного штатным установщиком.");
        return executable;
    }

    internal static string StageDirectory(Guid id) => Path.Combine(Path.GetTempPath(), $"DesktopPlanner.Update-{id:N}");

    internal static async Task StartAsync(Guid id, string executable, UpdateRelease release)
    {
        var helper = Path.Combine(StageDirectory(id), HelperName);
        await using (var source = File.OpenRead(executable))
        await using (var target = new FileStream(helper, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await source.CopyToAsync(target);

        using var pipe = new NamedPipeServerStream(PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var child = Start(helper, Mode, id.ToString("N"), Environment.ProcessId.ToString(),
            release.Version.ToString(3), release.InstallerSha256);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientId) || clientId != child.Id)
                throw new UpdateException("Не удалось подтвердить процесс обновления DesktopPlanner.");
            await ReceiveAsync(pipe, timeout.Token);
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
        }
        catch
        {
            pipe.Dispose();
            try
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or TimeoutException) { }
            throw;
        }
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 5 || !Guid.TryParseExact(args[1], "N", out var id)
            || !int.TryParse(args[2], out var parentId) || !Version.TryParse(args[3], out var version)
            || version.Build < 0 || version.Revision >= 0
            || !string.Equals(Environment.ProcessPath, Path.Combine(StageDirectory(id), HelperName), StringComparison.OrdinalIgnoreCase))
            return 1;

        var installerPath = Path.Combine(StageDirectory(id), GitHubUpdates.InstallerName(version));
        string? executable = null;
        var committed = false;
        var parentExited = false;
        var installed = false;
        string? failure = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var pipe = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverId) || serverId != parentId)
                return 1;
            using var parent = Process.GetProcessById(parentId);
            // Hold the original process handle before acknowledging readiness.
            _ = parent.SafeHandle;
            executable = RequireInstalledExecutable(parent.MainModule?.FileName);
            using var gate = new Mutex(false, UpdateMutex, out var created);
            if (!created) throw new UpdateException("Другое обновление DesktopPlanner уже выполняется.");
            await using var installer = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (!await GitHubUpdates.VerifyAsync(installer, args[4], timeout.Token))
                throw new UpdateException("Файл установщика изменился после загрузки.");
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            await ReceiveAsync(pipe, timeout.Token);
            committed = true;
            using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await parent.WaitForExitAsync(exitTimeout.Token);
            parentExited = true;

            installed = await InstallWithRetryAsync(installerPath, executable, version);
        }
        catch (Exception ex) when (ex is UpdateException or InvalidOperationException or OperationCanceledException
            or IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            failure = ex switch
            {
                UpdateException => ex.Message,
                OperationCanceledException => "Истекло время ожидания завершения DesktopPlanner.",
                _ => "Не удалось запустить установщик или завершить обновление."
            };
        }
        finally { TryDelete(installerPath); }

        if (!parentExited)
        {
            if (committed && failure is not null)
                MessageBox.Show(failure, "DesktopPlanner — обновление", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
        // The installer and the update mutex have both been released before starting the installed copy.
        try
        {
            using var restarted = Start(executable!, CleanupMode, id.ToString("N"), Environment.ProcessId.ToString());
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            failure = (failure is null ? "" : failure + "\n\n") + "Не удалось открыть DesktopPlanner автоматически. Запустите его через меню «Пуск».";
        }
        if (failure is null) return installed ? 0 : 1;
        MessageBox.Show(failure + "\n\nПовторить проверку можно через системный трей.",
            "DesktopPlanner — обновление", MessageBoxButton.OK, MessageBoxImage.Warning);
        return 1;
    }

    private static async Task<bool> InstallWithRetryAsync(string installer, string executable, Version version)
    {
        var directory = Path.GetDirectoryName(executable)!;
        var retry = false;
        do
        {
            if (File.Exists(executable))
            {
                var existing = ReadFileVersion(executable);
                if (existing > version || (existing == version && !retry))
                    throw new UpdateException("Эта или более новая версия уже установлена.");
            }
            string error;
            try
            {
                using var setup = Start(installer, "/SILENT", "/NORESTART", "/SUPPRESSMSGBOXES",
                    "/DESKTOPPLANNERUPDATE=1", $"/DIR={directory}");
                await setup.WaitForExitAsync();
                if (setup.ExitCode != 0)
                    error = $"Установщик завершился с кодом {setup.ExitCode}.";
                else if (ReadFileVersion(executable) == version)
                    return true;
                else
                    error = "После установки не удалось подтвердить новую версию приложения.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException)
            {
                error = "Не удалось запустить установщик или проверить результат установки.";
            }
            retry = MessageBox.Show(error + "\n\nПовторить установку?",
                "DesktopPlanner — обновление", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                == MessageBoxResult.Yes;
        } while (retry);
        return false;
    }

    internal static async Task CleanupAsync(string[] args)
    {
        if (args.Length != 3 || args[0] != CleanupMode || !Guid.TryParseExact(args[1], "N", out var id)
            || !int.TryParse(args[2], out var helperId)) return;
        try
        {
            using var process = Process.GetProcessById(helperId);
            if (string.Equals(process.MainModule?.FileName, Path.Combine(StageDirectory(id), HelperName), StringComparison.OrdinalIgnoreCase))
                await process.WaitForExitAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        Cleanup(id);
    }

    internal static void Cleanup(Guid id)
    {
        var directory = StageDirectory(id);
        TryDelete(Path.Combine(directory, HelperName));
        try { Directory.Delete(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Version ReadFileVersion(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    private static string PipeName(Guid id) => $"DesktopPlanner.Update.{id:N}";

    private static async Task ReceiveAsync(PipeStream pipe, CancellationToken token)
    {
        var response = new byte[1];
        await pipe.ReadExactlyAsync(response, token);
        if (response[0] != 1) throw new IOException("Invalid update handoff.");
    }

    private static Process Start(string path, params string[] arguments)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start update process.");
    }
}
