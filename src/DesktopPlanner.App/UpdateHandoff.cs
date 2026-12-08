using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    private const string SetupMutex = @"Local\DesktopPlanner.Setup";

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    internal static bool IsRunning() => MutexExists(UpdateMutex) || SetupIsRunning();

    private static bool SetupIsRunning() => MutexExists(SetupMutex) || UpdateInstaller.IsRunning();

    private static bool MutexExists(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var mutex)) return false;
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

    internal static string StageDirectory(Guid id) => UpdateStaging.DirectoryFor(UpdateStaging.Root, id);

    internal static async Task StartAsync(Guid id, string executable, UpdateRelease release)
    {
        if (SetupIsRunning()) throw new UpdateException("Установщик DesktopPlanner уже работает.");
        var helper = Path.Combine(StageDirectory(id), UpdateStaging.HelperName);
        using var source = File.OpenRead(executable);
        await using (var target = new FileStream(helper, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            await source.CopyToAsync(target);
        using var launchFile = UpdateStaging.OpenVerifiedFile(helper);
        source.Position = 0;
        var sourceHash = await SHA256.HashDataAsync(source);
        var helperHash = await SHA256.HashDataAsync(launchFile);
        if (!CryptographicOperations.FixedTimeEquals(sourceHash, helperHash))
            throw new UpdateException("Файл помощника обновления изменился.");

        using var pipe = new NamedPipeServerStream(PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var child = Start(helper, Mode, id.ToString("N"), Environment.ProcessId.ToString(),
            release.Version.ToString(3), release.InstallerSha256);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await pipe.WaitForConnectionAsync(timeout.Token);
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientId) || clientId != child.Id)
            throw new UpdateException("Не удалось подтвердить процесс обновления DesktopPlanner.");
        await ReceiveAsync(pipe, timeout.Token);
        await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 5 || !Guid.TryParseExact(args[1], "N", out var id)
            || !int.TryParse(args[2], out var parentId) || !Version.TryParse(args[3], out var version)
            || version.Build < 0 || version.Revision >= 0
            || !string.Equals(Environment.ProcessPath, Path.Combine(StageDirectory(id), UpdateStaging.HelperName), StringComparison.OrdinalIgnoreCase))
            return 1;

        var installerPath = Path.Combine(StageDirectory(id), GitHubUpdates.InstallerName(version));
        string? executable = null;
        var committed = false;
        var parentExited = false;
        var installed = false;
        string? failure = null;
        StreamWriter? log = null;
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
            using var stage = new UpdateStaging(UpdateStaging.Root, id, create: false);
            if (SetupIsRunning()) throw new UpdateException("Установщик DesktopPlanner уже работает.");
            log = new StreamWriter(new FileStream(Path.Combine(stage.DirectoryPath, UpdateStaging.LogName),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            Note(log, "Handoff authenticated.");
            using var installer = UpdateStaging.OpenVerifiedFile(installerPath);
            if (!await GitHubUpdates.VerifyAsync(installer, args[4], timeout.Token))
                throw new UpdateException("Файл установщика изменился после загрузки.");
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            await ReceiveAsync(pipe, timeout.Token);
            committed = true;
            using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await parent.WaitForExitAsync(exitTimeout.Token);
            parentExited = true;

            installed = await InstallWithRetryAsync(installerPath, executable, version, log);
        }
        catch (Exception ex) when (ex is UpdateException or InvalidOperationException or OperationCanceledException
            or IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            Note(log, $"Handoff failed ({ex.GetType().Name}, 0x{ex.HResult:X8}).");
            failure = ex switch
            {
                UpdateException => ex.Message,
                OperationCanceledException => "Истекло время ожидания завершения DesktopPlanner.",
                _ => "Не удалось запустить установщик или завершить обновление."
            };
        }

        using var diagnostics = log;
        if (!parentExited)
        {
            if (committed && failure is not null)
                MessageBox.Show(failure, "DesktopPlanner — обновление", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
        // The installer and the update mutex have both been released before starting the installed copy.
        try
        {
            if (SetupIsRunning()) throw new UpdateException("Установщик DesktopPlanner ещё работает.");
            using var restarted = installed
                ? Start(executable!, CleanupMode, id.ToString("N"), Environment.ProcessId.ToString())
                : Start(executable!);
            Note(log, "Restart launched.");
            var exit = restarted.WaitForExitAsync();
            if (await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(3))) == exit && !MutexExists(InstanceMutex))
                throw new UpdateException($"DesktopPlanner завершился при запуске (код {restarted.ExitCode}).");
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UpdateException)
        {
            Note(log, $"Restart failed ({ex.GetType().Name}, 0x{ex.HResult:X8}).");
            failure = (failure is null ? "" : failure + "\n\n") + "Не удалось открыть DesktopPlanner автоматически. Запустите его через меню «Пуск».";
        }
        if (failure is null) return installed ? 0 : 1;
        MessageBox.Show(failure + "\n\nПовторить проверку можно через системный трей.",
            "DesktopPlanner — обновление", MessageBoxButton.OK, MessageBoxImage.Warning);
        return 1;
    }

    private static async Task<bool> InstallWithRetryAsync(string installer, string executable, Version version, StreamWriter log)
    {
        var directory = Path.GetDirectoryName(executable)!;
        var attempt = 0;
        return await UpdateInstaller.RunWithRetryAsync(async retry =>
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
                if (SetupIsRunning()) throw new UpdateException("Другой установщик DesktopPlanner уже работает.");
                Note(log, "Starting setup.");
                var setupLog = Path.Combine(Path.GetDirectoryName(installer)!, UpdateStaging.SetupLogName(++attempt));
                try
                {
                    _ = File.GetAttributes(setupLog);
                    throw new IOException("Unexpected setup log entry.");
                }
                catch (FileNotFoundException) { }

                var exitCode = await UpdateInstaller.RunAsync(installer,
                    ["/SP-", "/SILENT", "/NORESTART", "/SUPPRESSMSGBOXES", "/DESKTOPPLANNERUPDATE=1",
                        $"/DIR={directory}", $"/LOG={setupLog}"],
                    () =>
                    {
                        Note(log, "Setup exceeds the two-minute warning threshold; still waiting.");
                        _ = Task.Run(() => MessageBox.Show(
                            "Установка идёт дольше обычного. DesktopPlanner дождётся её завершения. Не запускайте второй установщик.",
                            "DesktopPlanner — обновление", MessageBoxButton.OK, MessageBoxImage.Information));
                    });
                Note(log, $"Setup exited with code {exitCode}.");
                if (exitCode != 0)
                    error = $"Установщик завершился с кодом {exitCode}.";
                else if (ReadFileVersion(executable) == version)
                    return null;
                else
                    error = "После установки не удалось подтвердить новую версию приложения.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException)
            {
                Note(log, $"Setup failed ({ex.GetType().Name}, 0x{ex.HResult:X8}).");
                error = "Не удалось запустить установщик или проверить результат установки.";
            }
            return error;
        }, error => MessageBox.Show(error + "\n\nПовторить установку?",
                "DesktopPlanner — обновление", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                == MessageBoxResult.Yes, retry => Note(log, retry ? "Retry accepted." : "Retry declined."));
    }

    internal static async Task CleanupAsync(string[] args)
    {
        if (args.Length != 3 || args[0] != CleanupMode || !Guid.TryParseExact(args[1], "N", out var id)
            || !int.TryParse(args[2], out var helperId)) return;
        try
        {
            using var process = Process.GetProcessById(helperId);
            if (string.Equals(process.MainModule?.FileName, Path.Combine(StageDirectory(id), UpdateStaging.HelperName), StringComparison.OrdinalIgnoreCase))
                await process.WaitForExitAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        UpdateStaging.Cleanup(UpdateStaging.Root, id, inUse: IsRunning);
    }

    internal static void Sweep()
    {
        if (!IsRunning()) UpdateStaging.Sweep(UpdateStaging.Root, DateTime.UtcNow.AddDays(-7), IsRunning);
    }

    private static void Note(StreamWriter? log, string message)
    {
        try { log?.WriteLine($"{DateTimeOffset.UtcNow:O} {message}"); }
        catch (IOException) { }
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
        if (arguments.FirstOrDefault() == Mode)
            start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = UpdateStaging.Root;
        else
            start.Environment.Remove("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start update process.");
    }
}
