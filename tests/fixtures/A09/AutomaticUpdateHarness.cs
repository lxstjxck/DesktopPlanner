using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DesktopPlanner.Infrastructure;

namespace DesktopPlanner.App;

public partial class App
{
    private static string A09Root => Environment.GetEnvironmentVariable("DESKTOPPLANNER_A09_FIXTURE")!;
    private static bool A09Has(string marker) => File.Exists(Path.Combine(A09Root, marker));
    private static bool A09IsIdle() => A09Has("a09-auto") ? A09Has("a09-idle") : WindowsUpdateSafety.IsIdleFor(AutomaticUpdateIdle);
    private static void A09Write(string marker, string text)
    {
        if (A09Has("a09-auto")) File.AppendAllText(Path.Combine(A09Root, marker), text);
    }

    private static Task A09WaitAsync(TimeSpan wait, CancellationToken token) => Task.Delay(
        !A09Has("a09-auto") ? wait : wait == AutomaticUpdates<StagedAutomaticUpdate>.SafetyPoll
            ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2), token);

    private void StartA09Driver()
    {
        if (!A09Has("a09-auto")) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += async (_, _) =>
        {
            // This branch also runs in the opt-in dialog's nested dispatcher loop.
            if (Windows.OfType<GlassNotice>().SingleOrDefault(window => window.IsVisible
                    && window.Title == "Включить автоматическое обновление?") is { } prompt)
            {
                var button = (Button)((StackPanel)((StackPanel)((Border)prompt.Content).Child).Children[^1]).Children[1];
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            if (automaticSettingPending || LifecycleBusy || trackerChangePending || !A09Has("a09-command")) return;
            var command = File.ReadAllText(Path.Combine(A09Root, "a09-command")).Trim();
            File.Delete(Path.Combine(A09Root, "a09-command"));
            try
            {
                switch (command)
                {
                    case "toggle":
                        tray!.A09ToggleAutomaticUpdates();
                        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        while (automaticSettingPending) await Task.Delay(25);
                        break;
                    case "seed":
                        planner.NewTitle = "A09 automatic update task";
                        await planner.AddCommand.ExecuteAsync(null);
                        planner.Notes.Text = "A09 automatic update note";
                        break;
                    case "fail-save":
                        await SmokeDiagnostics.RunFixtureSqlAsync(Path.Combine(A09Root, "data"), """
                            CREATE TRIGGER a09_reject_insert BEFORE INSERT ON Tasks
                            BEGIN SELECT RAISE(ABORT, 'isolated A09'); END;
                            """);
                        planner.NewTitle = "A09 task requires retry";
                        await planner.AddCommand.ExecuteAsync(null);
                        if (planner.TodoSaveError is null) throw new InvalidOperationException("Expected write failure.");
                        break;
                    case "repair-save":
                        await SmokeDiagnostics.RunFixtureSqlAsync(Path.Combine(A09Root, "data"), "DROP TRIGGER a09_reject_insert;");
                        await planner.AddCommand.ExecuteAsync(null);
                        planner.EnsureWritesSucceeded();
                        break;
                    case "verify":
                        if (!planner.Todo.Any(task => task.Title == "A09 automatic update task")
                            || planner.Notes.Text != "A09 automatic update note")
                            throw new InvalidOperationException("The saved data did not survive re-launch.");
                        break;
                    case "exit":
                        await ExitAsync();
                        break;
                    default: throw new InvalidOperationException("Unexpected A09 command.");
                }
                A09Write("a09-results", $"{command} enabled={automaticUpdates!.Enabled}\n");
            }
            catch (Exception ex) { A09Write("a09-errors", ex + "\n"); }
        };
        timer.Start();
        A09Write("a09-started", $"{Environment.ProcessId} {typeof(App).Assembly.GetName().Version!.ToString(3)} enabled={automaticUpdates!.Enabled}\n");
    }
}

internal sealed partial class TrayController
{
    internal void A09ToggleAutomaticUpdates()
    {
        var item = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Автоматически обновлять приложение"));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }
}
