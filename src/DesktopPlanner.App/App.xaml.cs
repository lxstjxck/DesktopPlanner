using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using DesktopPlanner.Application;
using DesktopPlanner.Domain;
using DesktopPlanner.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
namespace DesktopPlanner.App;

public partial class App : System.Windows.Application
{
    private ServiceProvider? services;
    private readonly List<WidgetWindow> widgets = [];
    private readonly Dictionary<string, MonthTrackerViewModel> trackerModels = [];
    private readonly DispatcherTimer noteTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer desktopTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private PlannerViewModel planner = null!;
    private WindowsOverlayService overlay = null!;
    private IPlannerStore store = null!;
    private TrayController? tray;
    private string logsDirectory = "";


    private Mutex? instance;
    private bool interactionLocked, exiting;
    private bool updatePending, trackerChangePending;
    private bool LifecycleBusy => exiting || exitPending || resetPending || updatePending || tray?.LayoutOperationPending == true;
    private bool applyingUpdate;
    private static readonly TimeSpan SessionSaveBudget = TimeSpan.FromSeconds(3);
    private HwndSource? source;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == UpdateHandoff.Mode)
        {
            applyingUpdate = true;
            Shutdown(await UpdateHandoff.RunAsync(e.Args));
            return;
        }
        if (e.Args.Contains("--fullscreen-fixture")) { SmokeDiagnostics.RunFullscreenFixture(this); return; }
        var isolatedSmoke = e.Args.Contains("--smoke-test") && Environment.GetEnvironmentVariable("DESKTOPPLANNER_DATA_DIR") is not null;
        if (isolatedSmoke && e.Args.Contains("--dialog-smoke"))
        {
            var directory = Environment.GetEnvironmentVariable("DESKTOPPLANNER_DATA_DIR")!;
            Directory.CreateDirectory(directory);
            try
            {
                SmokeDiagnostics.VerifyUpdateDialog(directory);
                await SmokeDiagnostics.VerifyUpdateNoticesAsync(directory);
                Shutdown();
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(directory, "dialog-smoke-error.txt"), ex.ToString());
                Shutdown(1);
            }
            return;
        }
        if (!isolatedSmoke && UpdateHandoff.IsRunning()) { Shutdown(); return; }
        instance = new Mutex(true, isolatedSmoke ? $"Local\\DesktopPlanner.Smoke.{Environment.ProcessId}" : UpdateHandoff.InstanceMutex, out var created);
        if (!created || (!isolatedSmoke && UpdateHandoff.IsRunning())) { Shutdown(); return; }
        try
        {
            var directory = Environment.GetEnvironmentVariable("DESKTOPPLANNER_DATA_DIR")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopPlanner");
            Directory.CreateDirectory(directory);
            logsDirectory = Path.Combine(directory, "logs");
            Directory.CreateDirectory(logsDirectory);
            Log.Logger = new LoggerConfiguration().WriteTo.File(Path.Combine(logsDirectory, "planner-.txt"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}").CreateLogger();
            DispatcherUnhandledException += (_, args) => { Log.Fatal(args.Exception, "Unhandled UI exception"); Log.CloseAndFlush(); };
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            { Log.Fatal(args.ExceptionObject as Exception, "Unhandled process exception"); Log.CloseAndFlush(); };
            var collection = new ServiceCollection();
            collection.AddSingleton(_ => new SqlitePlannerStore(Path.Combine(directory, "planner.db")));
            collection.AddSingleton<IPlannerStore>(s => s.GetRequiredService<SqlitePlannerStore>());
            collection.AddSingleton<CalendarService>(); collection.AddSingleton<CalendarViewModel>(); collection.AddSingleton<MonthTrackerViewModel>();
            collection.AddSingleton<PlannerService>(); collection.AddSingleton<PlannerViewModel>(); collection.AddSingleton<WindowsOverlayService>();
            services = collection.BuildServiceProvider();
            store = services.GetRequiredService<IPlannerStore>();
            await store.InitializeAsync();
            planner = services.GetRequiredService<PlannerViewModel>();
            overlay = services.GetRequiredService<WindowsOverlayService>();
            await planner.LoadAsync();
            activeMonitors = await ReadStartupMonitorsAsync();
            var primary = activeMonitors.FirstOrDefault(m => m.IsPrimary) ?? activeMonitors.First();
            await store.ApplyLayoutPresetAsync(ReferenceLayout.Create(primary), ReferenceLayout.Version);
            var layouts = await store.GetLayoutsAsync();
            displayLayoutStore = new(store);
            displayProfiles = await displayLayoutStore.LoadAsync();
            if (!DisplayLayoutProfiles.SameSnapshot(activeMonitors, overlay.GetMonitors()))
                activeMonitors = await ReadStartupMonitorsAsync();
            foreach (var type in Enum.GetValues<WidgetType>().Where(type => type != WidgetType.MonthTracker))
                if (!layouts.Any(layout => layout.WidgetType == type)) layouts.Add(CreateDefaultLayout(type, activeMonitors));
            layouts = layouts.OrderBy(layout => layout.WidgetType == WidgetType.MonthTracker).ThenBy(layout => layout.Id)
                .Select(ValidateLayout).ToList();
            if (displayProfiles.SeedLegacy(layouts, activeMonitors)) await displayLayoutStore.SaveAsync(displayProfiles);
            var restoredBounds = displayProfiles.Resolve(layouts, activeMonitors);
            for (var index = 0; index < layouts.Count; index++)
            {
                var layout = layouts[index];
                MonthTrackerViewModel? tracker = null;
                if (layout.WidgetType == WidgetType.MonthTracker)
                {
                    tracker = layout.TrackerId == WidgetLayout.DefaultTrackerId
                        ? planner.MonthTracker : new MonthTrackerViewModel(store, layout.TrackerId, layout.TrackerColorHex);
                    tracker.SetColor(layout.TrackerColorHex);
                    if (layout.TrackerId != WidgetLayout.DefaultTrackerId) await tracker.LoadAsync();
                    trackerModels[layout.TrackerId] = tracker;
                }
                CreateWidget(layout, tracker, restoredBounds[index]);
            }
            automaticUpdateSettings = new(store);
            CreateTray();
#if DEBUG
            _ = Dispatcher.BeginInvoke(() =>
            {
                var handle = widgets[0].Handle;
                Log.Information("Desktop hierarchy:{NewLine}{Hierarchy}", Environment.NewLine,
                    overlay.DesktopHierarchyDiagnostic(handle));
                Log.Information("Desktop hit: {Hit}", overlay.DesktopHitDiagnostic(handle));
                Log.Information("Desktop render: {Render}", widgets[0].RenderDiagnostic());
                Log.Information("Desktop content hit: {Hit}", overlay.DesktopHitDiagnostic(widgets[0].ContentHandle));
            }, DispatcherPriority.ApplicationIdle);
#endif
            planner.Calendar.ShowRequested += () =>
            {
                var calendarWidget = widgets.FirstOrDefault(w => w.Layout.WidgetType == WidgetType.Week);
                calendarWidget?.SetVisible(true);
            };
            QueueDesktopRefresh();
            desktopTimer.Tick += (_, _) => RecoverDesktopHosts(); desktopTimer.Start();
            planner.Notes.Changed += () => { noteTimer.Stop(); noteTimer.Start(); };
            noteTimer.Tick += async (_, _) => { noteTimer.Stop(); try { await planner.Notes.SaveAsync(); } catch (Exception ex) { ShowSaveError(ex); } };
            overlay.InteractionToggleRequested += ToggleInteraction;
            StartDisplayLayoutMonitoring();
            if (!isolatedSmoke) await StartAutomaticUpdatesAsync(e.Args);
            Log.Information("DesktopPlanner started with {Count} widgets", widgets.Count);
            if (isolatedSmoke && e.Args.Contains("--verify-note-pages-reopen"))
            {
                var savedNotes = await store.GetNotePagesAsync();
                if (!savedNotes.Pages.Select(page => page.Text).SequenceEqual(SmokeDiagnostics.RestartNotes)
                    || planner.Notes.ActivePageId != savedNotes.Pages[1].Id || planner.Notes.Text != SmokeDiagnostics.RestartNotes[1])
                    throw new InvalidOperationException("Note pages or selection did not survive process restart");
                using var viewport = System.Text.Json.JsonDocument.Parse(await store.GetSettingAsync("CalendarViewport") ?? "{}");
                if (!(await store.GetTasksAsync()).Any(task => task.Title == "Pending shutdown task")
                    || !(await store.GetHabitDayMarksAsync(WidgetLayout.DefaultTrackerId, DateTime.Today, DateTime.Today.AddDays(1))).Any()
                    || !(await store.GetLayoutsAsync()).Single(layout => layout.WidgetType == WidgetType.Notes).IsPositionLocked
                    || viewport.RootElement.GetProperty("Hour").GetDouble() != 9)
                    throw new InvalidOperationException("Pending task, tracker, layout or calendar viewport did not survive session ending");
                Log.Information("Note pages and selection survived process restart");
                await ExitAsync();
                return;
            }
            if (e.Args.Contains("--smoke-test"))
            {
                if (Environment.GetEnvironmentVariable("DESKTOPPLANNER_DATA_DIR") is null)
                    throw new InvalidOperationException("Smoke test requires an isolated DESKTOPPLANNER_DATA_DIR.");
                await SmokeDiagnostics.VerifyResetRacesAsync(directory);
                await SmokeDiagnostics.CaptureEmptyWidgetsAsync(widgets, directory);
                planner.NewTitle = "Спланировать неделю"; await planner.AddCommand.ExecuteAsync(null);
                planner.NewTitle = "Проверить сохранение виджетов"; await planner.AddCommand.ExecuteAsync(null);
                var completedTask = planner.Todo.Last();
                await planner.CompleteCommand.ExecuteAsync(completedTask);
                await planner.RestoreCommand.ExecuteAsync(planner.Completed.First(t => t.Id == completedTask.Id));
                await planner.CompleteCommand.ExecuteAsync(planner.Todo.First(t => t.Id == completedTask.Id));
                planner.Notes.Text = "На этой неделе\n\n• Выбрать главное\n• Оставить время для отдыха\n\nЗаметки сохраняются автоматически.";
                await SmokeDiagnostics.VerifyNotePagesAsync(widgets.Single(w => w.Layout.WidgetType == WidgetType.Notes), store, directory);
                var calendar = planner.Calendar;
                await planner.MonthTracker.ToggleDayCommand.ExecuteAsync(DateTime.Today);
                if (!(await store.GetHabitDayMarksAsync(WidgetLayout.DefaultTrackerId, DateTime.Today, DateTime.Today.AddDays(1))).Any()) throw new InvalidOperationException("Month tracker mark was not saved");
                calendar.NewTitle = "Встреча с дизайнером"; calendar.NewDescription = "Обсудить макеты";
                await calendar.AddInboxCommand.ExecuteAsync(null);
                var inboxId = calendar.Inbox.Last().Id;
                await calendar.ScheduleAsync(new CalendarDrag(CalendarSource.Inbox, inboxId), calendar.WeekStart.AddHours(9));
                if (!calendar.LastOperationSucceeded || calendar.Inbox.Any(i => i.Id == inboxId)) throw new InvalidOperationException("Inbox conversion failed");
                var taskId = planner.Todo.First().Id;
                await calendar.ScheduleAsync(new CalendarDrag(CalendarSource.Task, taskId), calendar.WeekStart.AddHours(9.5));
                var taskEventId = planner.Todo.First(t => t.Id == taskId).CalendarEventId ?? throw new InvalidOperationException("Task was not linked");
                await calendar.ScheduleAsync(new CalendarDrag(CalendarSource.Event, taskEventId), calendar.WeekStart.AddHours(10));
                await calendar.ResizeAsync(taskEventId, calendar.WeekStart.AddHours(11.5));
                if (!calendar.LastOperationSucceeded || planner.Todo.First(t => t.Id == taskId).ScheduledEnd != calendar.WeekStart.AddHours(11.5)) throw new InvalidOperationException("Linked duration was not saved");
                await planner.CompleteCommand.ExecuteAsync(planner.Todo.First(t => t.Id == taskId));
                if (calendar.Events.Any(e => e.Id == taskEventId)) throw new InvalidOperationException("Completed task remained visible in calendar");
                await planner.RestoreCommand.ExecuteAsync(planner.Completed.First(t => t.Id == taskId));
                if (!calendar.Events.Any(e => e.Id == taskEventId)) throw new InvalidOperationException("Restored task lost its calendar event");
                calendar.NewTitle = "Позвонить Ивану"; await calendar.AddInboxCommand.ExecuteAsync(null);
                var currentWeek = calendar.WeekStart;
                await calendar.NextWeekCommand.ExecuteAsync(null); await calendar.PreviousWeekCommand.ExecuteAsync(null);
                if (calendar.WeekStart != currentWeek || !calendar.Events.Any(e => e.Id == taskEventId)) throw new InvalidOperationException("Week navigation failed");
                var weekWindow = widgets.Single(w => w.Layout.WidgetType == WidgetType.Week);
                await SmokeDiagnostics.VerifyEventEditorAsync(weekWindow, calendar.Events.Single(item => item.Id == taskEventId), calendar, directory);
                await SmokeDiagnostics.VerifyContextMenusAsync(widgets.Single(w => w.Layout.WidgetType == WidgetType.MonthTracker),
                    weekWindow, widgets.Single(w => w.Layout.WidgetType == WidgetType.Todo), directory);
                await tray!.VerifyMenuAppearanceAsync(directory);
                await VerifySaveFailureAsync(directory);
                await VerifyCalendarAndTrackerSaveFailureAsync(directory, taskEventId);
                await SmokeDiagnostics.CaptureTrackerContrastAsync(
                    widgets.Single(w => w.Layout.WidgetType == WidgetType.MonthTracker), planner.MonthTracker, directory);
                await SmokeDiagnostics.VerifyPopulatedWidgetsAsync(widgets, store, directory);
                // Keep the real preset dimensions for visual QA.
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                foreach (var widget in widgets)
                {
                    widget.Measure(new Size(widget.Width, widget.Height));
                    widget.Arrange(new Rect(0, 0, widget.Width, widget.Height));
                    widget.UpdateLayout();
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    if (widget.Layout.WidgetType == WidgetType.Week) await SmokeDiagnostics.VerifySmoothScrollAsync(widget);
                    widget.RefreshGlass();
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)widget.ActualWidth, (int)widget.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    var content = (FrameworkElement)widget.Content;
                    content.Measure(new Size(widget.Width, widget.Height)); content.Arrange(new Rect(0, 0, widget.Width, widget.Height)); content.UpdateLayout();
                    bitmap.Render(content);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(directory, widget.Layout.WidgetType + ".png")); encoder.Save(file);
                }
                SmokeDiagnostics.SaveLayoutPreview(widgets, directory);
                if (e.Args.Contains("--fullscreen-smoke"))
                {
                    await VerifyDisplayLayoutSmokeAsync();
                    var hidden = widgets.Single(w => w.Layout.WidgetType == WidgetType.Notes);
                    hidden.SetVisible(false);
                    await SmokeDiagnostics.RunDesktopProbeAsync((process, phase) =>
                    {
                        foreach (var widget in widgets)
                        {
                            var handle = widget.Handle;
                            if (widget.IsVisible != widget.Layout.IsVisible || !overlay.IsDesktopOwned(handle) || overlay.IsTopmost(handle))
                                throw new InvalidOperationException($"Desktop hosting failed for {widget.Title} in phase {phase}: visible={widget.IsVisible}, desired={widget.Layout.IsVisible}, owned={overlay.IsDesktopOwned(handle)}, topmost={overlay.IsTopmost(handle)}, {overlay.DesktopHitDiagnostic(handle)}");
                        }
                        if (Windows.Count != 0 || tray is null) throw new InvalidOperationException("Unexpected settings window or missing tray");
                    });
                    if (widgets.Any(w => overlay.IsTopmost(w.Handle))) throw new InvalidOperationException("Widget became topmost");
                    if (hidden.IsVisible || hidden.Layout.IsVisible) throw new InvalidOperationException("Fullscreen restored an intentionally hidden widget");
                    hidden.SetVisible(true);
                    var restored = widgets.Single(w => w.Layout.WidgetType == WidgetType.Todo);
                    restored.RefreshDesktopVisibility();
                    Log.Information("Desktop hit: {Hit}", overlay.DesktopHitDiagnostic(restored.Handle));
                    Log.Information("Native desktop probe passed: hosted visibility, fullscreen/maximized/minimized fixture and tray only");
                    if (e.Args.Contains("--desktop-input-smoke"))
                    {
                        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                        try
                        {
                            shell.MinimizeAll(); await Task.Delay(900);
                            foreach (var widget in widgets) widget.RefreshDesktopVisibility();
                            overlay.Place(restored.Handle, primary.X, primary.Y);
                            restored.Opacity = 1; restored.InvalidateVisual(); restored.UpdateLayout();
                            await Task.Delay(300);
                            Log.Information("Native widget state: visible={Visible}, opacity={Opacity}, enabled={Enabled}, size={Width}x{Height}", restored.IsVisible, restored.Opacity, restored.IsEnabled, restored.ActualWidth, restored.ActualHeight);
                            Log.Information("Uncovered desktop hit: {Hit}", overlay.DesktopHitDiagnostic(restored.Handle));
                            if (!overlay.DesktopReceivesPointer(restored.Handle)) throw new InvalidOperationException("Desktop widget is not interactive");
                            var position = overlay.GetPosition(restored.Handle);
                            using var capture = new System.Drawing.Bitmap((int)restored.Width, (int)restored.Height);
                            SmokeDiagnostics.CaptureDesktop(capture, (int)position.X, (int)position.Y);
                            capture.Save(Path.Combine(directory, "DesktopNative.png"));
                            await SmokeDiagnostics.VerifyAltTabAsync(overlay, widgets);
                        }
                        finally { shell.UndoMinimizeALL(); System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
                    }
                }
                ToggleInteraction(); ToggleInteraction();
                // Exercise reset only against the isolated smoke-test database.
                var taskCount = planner.Todo.Count + planner.Completed.Count;
                await SmokeDiagnostics.VerifyResetDialogAsync(ResetDataAsync, QueueDesktopRefresh, false, directory);
                if (planner.Todo.Count + planner.Completed.Count != taskCount || (await store.GetTasksAsync()).Count != taskCount)
                    throw new InvalidOperationException("Cancelling reset changed tasks");
                await SmokeDiagnostics.VerifyResetDialogAsync(ResetDataAsync, QueueDesktopRefresh, true, directory);
                if (planner.Todo.Count != 0 || planner.Completed.Count != 0 || planner.Notes.Text != "" || planner.Notes.CanDelete
                    || planner.Calendar.Events.Count != 0 || planner.Calendar.Inbox.Count != 0
                    || (await store.GetHabitDayMarksAsync(WidgetLayout.DefaultTrackerId, DateTime.Today, DateTime.Today.AddDays(1))).Count != 0)
                    throw new InvalidOperationException("Reset did not clear every widget");
                await planner.Notes.SaveAsync();
                if ((await store.GetTasksAsync()).Count != 0 || (await store.GetNotePagesAsync()).Pages.Single().Text != "" || await store.UndoCalendarAsync())
                    throw new InvalidOperationException("Reset data was restored by a pending save or undo");
                if (!e.Args.Contains("--skip-update-dialog"))
                {
                    SmokeDiagnostics.VerifyUpdateDialog(directory);
                    await SmokeDiagnostics.VerifyUpdateNoticesAsync(directory);
                }
                // Exercise a veto with pending edits, then the successful session-end path.
                planner.Notes.Text = SmokeDiagnostics.RestartNotes[0];
                planner.Notes.AddPageCommand.Execute(null);
                planner.Notes.Text = SmokeDiagnostics.RestartNotes[1];
                planner.NewTitle = "Pending shutdown task";
                _ = planner.AddCommand.ExecuteAsync(null);
                _ = planner.MonthTracker.ToggleDayCommand.ExecuteAsync(DateTime.Today);
                widgets.Single(widget => widget.Layout.WidgetType == WidgetType.Notes).SetPositionLocked(true);
                if (TryPrepareSessionEnd(TimeSpan.Zero))
                    throw new InvalidOperationException("Session end was accepted before an asynchronous save finished");
                using var sessionSmokeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (exitPending) await Task.Delay(20, sessionSmokeTimeout.Token);
                if (widgets.Any(widget => !widget.IsEnabled))
                    throw new InvalidOperationException("Session veto did not restore widget input");
                resetPending = true;
                try
                {
                    if (TryPrepareSessionEnd(SessionSaveBudget))
                        throw new InvalidOperationException("Session end bypassed the reset guard");
                }
                finally { resetPending = false; }
                planner.Notes.Text = "Pending edit";
                planner.Notes.Text = SmokeDiagnostics.RestartNotes[1];
                planner.Calendar.SetViewport(9, true);
                if (!TryPrepareSessionEnd(SessionSaveBudget))
                    throw new InvalidOperationException("Session end was vetoed after saving the planner");
                Log.Information("Session-ending probe passed: veto, resumed input, lifecycle guard and saved state");
                CompleteExit();
            }
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            if (!e.Args.Contains("--smoke-test"))
                GlassNotice.ShowPrompt("Не удалось запустить DesktopPlanner", ex.ToString(), NoticeTone.Error,
                    title: "DesktopPlanner: ошибка запуска");
            Shutdown(1);
            return;
        }
        if (!isolatedSmoke)
        {
            _ = Task.Run(async () =>
            {
                await UpdateHandoff.CleanupAsync(e.Args);
                UpdateHandoff.Sweep();
            });
        }
    }
    private static WidgetLayout CreateDefaultLayout(WidgetType type, IReadOnlyList<MonitorArea> monitors)
    {
        var monitor = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
        if (monitor is null) return new WidgetLayout { WidgetType = type };
        return ReferenceLayout.Create(monitor).Single(l => l.WidgetType == type);
    }
    private WidgetLayout ValidateLayout(WidgetLayout layout)
    {
        try { layout.Validate(); return layout; }
        catch (ArgumentOutOfRangeException ex)
        {
            Log.Warning(ex, "Reset invalid layout {Type}", layout.WidgetType);
            var fallback = CreateDefaultLayout(layout.WidgetType, activeMonitors);
            fallback.TrackerId = layout.TrackerId;
            fallback.TrackerTitle = layout.TrackerTitle;
            fallback.TrackerColorHex = layout.TrackerColorHex;
            fallback.IsVisible = layout.IsVisible;
            fallback.IsPositionLocked = layout.IsPositionLocked;
            return fallback;
        }
    }
    private WidgetWindow CreateWidget(WidgetLayout layout, MonthTrackerViewModel? tracker, WidgetBounds bounds)
    {
        var widget = new WidgetWindow(layout, planner, store, overlay, tracker, () => !DisplayChangePending, CommitWidgetGeometry);
        widget.SaveFailed += ShowSaveError;
        widget.AddTrackerRequested += AddTrackerAsync;
        ApplyWidgetBounds(widget, bounds, activeMonitors);
        widget.SetInteractionLock(interactionLocked);
        widgets.Add(widget);
        tray?.RefreshWidgets();
        widget.RefreshDesktopVisibility();
        return widget;
    }
    private async void AddTrackerAsync()
    {
        if (LifecycleBusy || trackerChangePending) return;
        if (widgets.Count(widget => widget.Layout.WidgetType == WidgetType.MonthTracker) >= 4)
        { tray?.Notify("Можно добавить не более четырёх трекеров."); return; }
        trackerChangePending = true;
        try
        {
            if (!VerifyDisplaySnapshot()) return;
            var monitors = activeMonitors;
            var primary = monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors[0];
            var layout = CreateDefaultLayout(WidgetType.MonthTracker, monitors);
            var count = widgets.Count(widget => widget.Layout.WidgetType == WidgetType.MonthTracker);
            var slot = Enumerable.Range(2, 3).FirstOrDefault(number => !widgets.Any(widget => widget.Layout.WidgetType == WidgetType.MonthTracker && widget.Title == $"Трекер {number}"));
            if (slot == 0) slot = count + 1;
            layout.TrackerId = Guid.NewGuid().ToString("N"); layout.TrackerTitle = $"Трекер {slot}";
            layout.TrackerColorHex = new[] { "#7EE2A8", "#FFD166", "#FF8FA3" }[slot - 2];
            var bounds = WidgetBounds.From(layout);
            layout.X = Math.Clamp(layout.X + count * 32, primary.X,
                primary.X + Math.Max(0, primary.Width - bounds.PixelWidth(primary.DpiScale)));
            layout.Y = Math.Clamp(layout.Y + count * 32, primary.Y,
                primary.Y + Math.Max(0, primary.Height - bounds.PixelHeight(primary.DpiScale)));
            await store.SaveLayoutAsync(layout);
            var tracker = new MonthTrackerViewModel(store, layout.TrackerId, layout.TrackerColorHex);
            await tracker.LoadAsync(); trackerModels.Add(layout.TrackerId, tracker);
            var widget = CreateWidget(layout, tracker, WidgetBounds.From(layout));
            RememberWidgetBounds([widget]);
            QueueDesktopRefresh();
        }
        catch (Exception ex) { ShowSaveError(ex); }
        finally { trackerChangePending = false; }
    }
    private async Task DeleteTrackerAsync(WidgetWindow widget)
    {
        var id = widget.Layout.TrackerId;
        if (LifecycleBusy || trackerChangePending || !widgets.Contains(widget) || widget.Layout.WidgetType != WidgetType.MonthTracker || id == WidgetLayout.DefaultTrackerId) return;
        trackerChangePending = true;
        try
        {
            widget.PrepareForRemoval();
            await widget.FlushAsync();
            if (trackerModels.TryGetValue(id, out var tracker)) await tracker.WhenIdleAsync();
            await store.DeleteTrackerAsync(id);
            widget.CloseForExit();
            widgets.Remove(widget);
            trackerModels.Remove(id);
            if (displayProfiles.Remove(WidgetKey.From(widget.Layout))) MarkDisplayProfilesDirty();
            tray?.RefreshWidgets();
            QueueDesktopRefresh();
        }
        catch (Exception ex) { widget.CancelRemoval(); ShowSaveError(ex); }
        finally { trackerChangePending = false; }
    }
    private void CreateTray()
    {
        source = new HwndSource(new HwndSourceParameters("DesktopPlanner messages") { ParentWindow = new nint(-3), WindowStyle = 0, Width = 0, Height = 0 });
        source.AddHook(WindowMessage);
        tray = new TrayController(widgets, ToggleInteraction, () => interactionLocked,
            () =>
            {
                try
                {
                    if (VerifyDisplaySnapshot()) RecoverWidgetBounds(activeMonitors);
                    foreach (var widget in widgets) widget.SetVisible(true);
                    QueueDesktopRefresh();
                }
                catch (Exception ex) { ShowSaveError(ex); }
            },
            async () =>
            {
                try
                {
                    if (!VerifyDisplaySnapshot()) return;
                    var primary = activeMonitors.FirstOrDefault(m => m.IsPrimary) ?? activeMonitors[0];
                    var presets = ReferenceLayout.Create(primary);
                    var arranged = widgets.Where(widget => !widget.Layout.IsPositionLocked &&
                        (widget.Layout.WidgetType != WidgetType.MonthTracker || widget.Layout.TrackerId == WidgetLayout.DefaultTrackerId)).ToArray();
                    foreach (var widget in arranged)
                        widget.ApplyPreset(presets.Single(layout => layout.WidgetType == widget.Layout.WidgetType), primary.DpiScale);
                    if (DisplayChangePending)
                    {
                        reapplyDisplayBounds = true;
                        return;
                    }
                    RememberWidgetBounds(arranged);
                    await SaveDisplayProfilesAsync();
                    foreach (var widget in widgets) await widget.FlushAsync(); QueueDesktopRefresh();
                }
                catch (Exception ex) { ShowSaveError(ex); }
            }, DeleteTrackerAsync, ResetDataAsync, OpenLogs, ExitAsync, CheckUpdatesAsync, () => LifecycleBusy,
            () => automaticUpdates?.Enabled == true, ToggleAutomaticUpdatesAsync, () => automaticSaving);
        if (!overlay.RegisterShortcut(source.Handle)) tray.Notify("Ctrl+Shift+Space занято. Переключайте блокировку через трей.");
    }    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    { handled = overlay.ProcessMessage(message, wParam); return 0; }
    private bool desktopRefreshPending;
    private void RecoverDesktopHosts()
    {
        if (exiting || exitPending || services is null || DisplayChangePending || widgets.Any(widget => widget.IsMoving)) return;
        try
        {
            RefreshDesktopWidgets();
        }
        catch (Exception ex) { Log.Warning(ex, "Desktop host recovery will retry"); }
    }
    private void QueueDesktopRefresh()
    {
        if (exiting || exitPending || desktopRefreshPending) return;
        desktopRefreshPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            desktopRefreshPending = false;
            if (exiting || exitPending || DisplayChangePending || widgets.Any(widget => widget.IsMoving)) return;
            try
            {
                RefreshDesktopWidgets();
            }
            catch (Exception ex) { ShowSaveError(ex); }
        }, DispatcherPriority.Normal);
    }
    private void RefreshDesktopWidgets()
    {
        var parent = widgets.Any(widget => widget.Layout.IsVisible) ? overlay.GetDesktopParent() : 0;
        foreach (var widget in widgets) widget.RefreshDesktopVisibility(parent);
    }
    private void ToggleInteraction()
    {
        if (!exitPending && !resetPending) SetInteraction(!interactionLocked);
    }
    private void SetInteraction(bool locked)
    {
        interactionLocked = locked;
        foreach (var widget in widgets) widget.SetInteractionLock(locked);

    }
    private void ShowSaveError(Exception ex)
    { Log.Error(ex, "Save or window operation failed"); tray?.Notify("Ошибка: " + ex.Message + " · повторите сохранение перед выходом."); }
    private bool exitPending;
    private void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(logsDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(logsDirectory) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowSaveError(ex); }
    }
    private bool resetPending;
    private async Task ResetDataAsync()
    {
        if (LifecycleBusy || trackerChangePending) return;
        resetPending = true;
        var resumeNoteTimer = false;
        try
        {
            Log.Information("Data reset confirmation opened");
            if (new ResetConfirmationWindow().ShowDialog() != true)
            { Log.Information("Data reset cancelled"); return; }
            Log.Information("Data reset confirmed");
            tray?.CloseMenu();
            foreach (var widget in widgets) widget.IsEnabled = false;
            resumeNoteTimer = noteTimer.IsEnabled;
            noteTimer.Stop();
            await planner.ResetDataAsync(trackerModels.Values);
            foreach (var widget in widgets) ClearTextUndo(widget);
            resumeNoteTimer = false;
            Log.Information("All widget data and undo history cleared");
            tray?.Notify("Все данные удалены из виджетов.");
        }
        catch (Exception ex) { ShowSaveError(ex); }
        finally
        {
            resetPending = false;
            foreach (var widget in widgets) widget.IsEnabled = true;
            if (resumeNoteTimer) noteTimer.Start();
        }
    }
    private static void ClearTextUndo(DependencyObject element)
    {
        if (element is System.Windows.Controls.Primitives.TextBoxBase text && text.IsUndoEnabled)
        {
            text.SetCurrentValue(System.Windows.Controls.Primitives.TextBoxBase.IsUndoEnabledProperty, false);
            text.SetCurrentValue(System.Windows.Controls.Primitives.TextBoxBase.IsUndoEnabledProperty, true);
        }
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            ClearTextUndo(System.Windows.Media.VisualTreeHelper.GetChild(element, i));
    }
    private async Task VerifySaveFailureAsync(string directory)
    {
        var todo = widgets.Single(w => w.Layout.WidgetType == WidgetType.Todo);
        var completed = widgets.Single(w => w.Layout.WidgetType == WidgetType.Completed);
        var completedId = planner.Completed.First().Id;
        await SmokeDiagnostics.RunFixtureSqlAsync(directory, """
            CREATE TRIGGER smoke_reject_insert BEFORE INSERT ON Tasks BEGIN SELECT RAISE(ABORT, 'isolated smoke'); END;
            CREATE TRIGGER smoke_reject_update BEFORE UPDATE ON Tasks BEGIN SELECT RAISE(ABORT, 'isolated smoke'); END;
            """);

        planner.NewTitle = "Повторить после ошибки";
        try
        {
            await planner.AddCommand.ExecuteAsync(null);
            await planner.RestoreCommand.ExecuteAsync(planner.Completed.Single(t => t.Id == completedId));
            await SmokeDiagnostics.CaptureSaveErrorsAsync(todo, completed, directory);
            if (planner.NewTitle.Length == 0 || !planner.Completed.Single(t => t.Id == completedId).IsCompleted)
                throw new InvalidOperationException("Failed task writes consumed the input or changed the visible task");

            if (TryPrepareSessionEnd(SessionSaveBudget) || exitPending || widgets.Any(w => !w.IsEnabled))
                throw new InvalidOperationException("The session-end query accepted a failed write or left input disabled");
            await ExitAsync();
            if (exiting || widgets.Any(w => !w.IsEnabled))
                throw new InvalidOperationException("Exit accepted a failed task write or left input disabled");
            var started = false;
            try
            {
                await SaveAndExitAsync(() => { started = true; return Task.CompletedTask; });
                throw new InvalidOperationException("Update accepted a failed task write");
            }
            catch (UpdateException) when (!started && !exiting && widgets.All(w => w.IsEnabled)) { }
        }
        finally
        {
            await SmokeDiagnostics.RunFixtureSqlAsync(directory, "DROP TRIGGER smoke_reject_insert; DROP TRIGGER smoke_reject_update;");
        }
        await planner.AddCommand.ExecuteAsync(null);
        if (planner.TodoSaveError is not null || planner.CompletedSaveError is null)
            throw new InvalidOperationException("Retry cleared the wrong task write errors");
        await planner.RestoreCommand.ExecuteAsync(planner.Completed.Single(t => t.Id == completedId));
        await planner.CompleteCommand.ExecuteAsync(planner.Todo.Single(t => t.Id == completedId));
        planner.EnsureWritesSucceeded();
        Serilog.Log.Information("Save failure probe passed: widget errors, exit/update veto and successful retry");
    }

    private async Task VerifyCalendarAndTrackerSaveFailureAsync(string directory, Guid eventId)
    {
        await SmokeDiagnostics.RunFixtureSqlAsync(directory, """
            CREATE TRIGGER smoke_reject_event BEFORE UPDATE ON Events BEGIN SELECT RAISE(ABORT, 'isolated smoke'); END;
            CREATE TRIGGER smoke_reject_mark BEFORE INSERT ON HabitDayMarks BEGIN SELECT RAISE(ABORT, 'isolated smoke'); END;
            """);
        var day = planner.MonthTracker.Days.First(d => d.IsInMonth && !d.IsToday).Date;
        try
        {
            await planner.Calendar.SetColorAsync(eventId, "#698BAA");
            await planner.MonthTracker.ToggleDayCommand.ExecuteAsync(day);
            // An unrelated successful read must not clear either write failure.
            await planner.Calendar.RefreshAsync();
            await planner.MonthTracker.TodayCommand.ExecuteAsync(null);
            await ExitAsync();
            if (exiting || widgets.Any(w => !w.IsEnabled))
                throw new InvalidOperationException("Exit accepted a failed calendar write");
        }
        finally
        {
            await SmokeDiagnostics.RunFixtureSqlAsync(directory, "DROP TRIGGER smoke_reject_event; DROP TRIGGER smoke_reject_mark;");
        }
        await planner.Calendar.SetColorAsync(eventId, "#698BAA");
        planner.Calendar.EnsureWritesSucceeded();
        await ExitAsync();
        if (exiting || widgets.Any(w => !w.IsEnabled))
            throw new InvalidOperationException("Exit accepted a failed tracker write");
        await planner.MonthTracker.ToggleDayCommand.ExecuteAsync(day);
        planner.MonthTracker.EnsureWritesSucceeded();
        Serilog.Log.Information("Calendar and tracker write failure probe passed: exit veto and successful retry");
    }

    private async Task ExitAsync()
    {
        if (LifecycleBusy || trackerChangePending) return;
        try { await SaveAndExitAsync(); }
        catch (Exception ex) { ShowSaveError(ex); }
    }

    private Task CheckUpdatesAsync() => automaticUpdates?.RunManualAsync(CheckManualUpdatesAsync) ?? CheckManualUpdatesAsync();

    private async Task CheckManualUpdatesAsync()
    {
        if (LifecycleBusy) return;
        if (trackerChangePending)
        {
            tray?.Notify("Дождитесь сохранения трекера и повторите проверку.");
            return;
        }
        updatePending = true;
        try
        {
            var updater = new GitHubUpdates();
            var current = typeof(App).Assembly.GetName().Version!;
            var release = await updater.CheckAsync(current, CancellationToken.None);
            if (release is null)
            {
                tray?.Notify($"Обновлений нет. Установлена версия {current.ToString(3)}.");
                return;
            }

            var window = new UpdateConfirmationWindow(current, release.Version, release.Notes, async (dialog, progress, token) =>
            {
                var executable = UpdateHandoff.RequireInstalledExecutable(Environment.ProcessPath);
                var id = Guid.NewGuid();
                var installer = Path.Combine(UpdateHandoff.StageDirectory(id), GitHubUpdates.InstallerName(release.Version));
                var handedOff = false;
                try
                {
                    using var stage = new UpdateStaging(UpdateStaging.Root, id, create: true);
                    await updater.DownloadAsync(release, installer, progress, token);
                    token.ThrowIfCancellationRequested();
                    dialog.BeginHandoff();
                    await SaveAndExitAsync(async () =>
                    {
                        await UpdateHandoff.StartAsync(id, executable, release);
                        handedOff = true;
                        dialog.AllowShutdown();
                    });
                }
                finally
                {
                    dialog.EndHandoff();
                    if (!handedOff) UpdateStaging.Cleanup(UpdateStaging.Root, id, inUse: UpdateHandoff.IsRunning);
                }
            });
            window.ShowDialog();
        }
        catch (Exception ex) { tray?.Notify(UpdateError.Message(ex)); }
        finally { updatePending = false; }
    }

    private async Task SaveAndExitAsync(Func<Task>? handoff = null)
    {
        SuspendPlannerForExit();
        try
        {
            try
            {
                await FlushPlannerStateAsync();
            }
            catch (Exception ex) when (handoff is not null)
            {
                ShowSaveError(ex);
                throw new UpdateException("Не удалось сохранить данные. Установщик не запущен. Повторите попытку.");
            }
            if (handoff is not null) await handoff();
            CompleteExit();
        }
        finally
        {
            if (!exiting) ResumePlannerAfterVeto();
        }
    }

    private void SuspendPlannerForExit()
    {
        exitPending = true;
        tray?.CloseMenu();
        noteTimer.Stop();
        foreach (var widget in widgets) widget.IsEnabled = false;
    }

    private async Task FlushPlannerStateAsync()
    {
        await planner.DrainAsync(trackerModels.Values);
        planner.EnsureWritesSucceeded();
        planner.Calendar.EnsureWritesSucceeded();
        foreach (var tracker in trackerModels.Values) tracker.EnsureWritesSucceeded();
        await planner.Calendar.FlushViewportAsync();
        await planner.Notes.SaveAsync();
        await SaveDisplayProfilesAsync();
        foreach (var widget in widgets) await widget.FlushAsync();
    }

    private void CompleteExit()
    {
        exiting = true;
        foreach (var widget in widgets) widget.CloseForExit();
        Shutdown();
    }

    private void ResumePlannerAfterVeto()
    {
        exitPending = false;
        foreach (var widget in widgets) widget.IsEnabled = true;
        noteTimer.Start();
    }

    private bool TryPrepareSessionEnd(TimeSpan budget)
    {
        if (exiting) return true;
        if (applyingUpdate || LifecycleBusy || trackerChangePending || tray is null) return false;

        SuspendPlannerForExit();
        var frame = new DispatcherFrame();
        var save = FlushForSessionEndAsync(frame);
        if (!save.IsCompleted && budget > TimeSpan.Zero)
        {
            // WPF calls Shutdown as soon as the query is accepted. Keep processing UI/DB
            // continuations until the save finishes or our portion of the OS deadline expires.
            var timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = budget };
            timer.Tick += (_, _) => frame.Continue = false;
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            catch (InvalidOperationException ex) { Log.Warning(ex, "Unable to process the session-ending save"); }
            finally { timer.Stop(); }
        }

        if (save.IsCompletedSuccessfully) return true;

        // A veto keeps the container alive. Let outstanding saves finish before re-enabling input.
        _ = RecoverFromSessionVetoAsync(save);
        return false;
    }

    private async Task FlushForSessionEndAsync(DispatcherFrame frame)
    {
        try { await FlushPlannerStateAsync(); }
        finally { frame.Continue = false; }
    }

    private async Task RecoverFromSessionVetoAsync(Task save)
    {
        try
        {
            await save;
            Log.Information("Session-ending save completed after the shutdown query was declined");
        }
        catch (Exception ex) { ShowSaveError(ex); }
        finally { ResumePlannerAfterVeto(); }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (e.Cancel || exiting) return;
        e.Cancel = !TryPrepareSessionEnd(SessionSaveBudget);
        if (!e.Cancel)
        {
            exiting = true;
            foreach (var widget in widgets) widget.CloseForExit();
        }
    }
    protected override void OnExit(ExitEventArgs e)
    {
        automaticUpdates?.Dispose();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        displayTimer.Stop(); profileTimer.Stop();
        source?.RemoveHook(WindowMessage); source?.Dispose(); tray?.Dispose(); noteTimer.Stop(); desktopTimer.Stop();
        services?.Dispose(); instance?.Dispose(); Log.CloseAndFlush(); base.OnExit(e);
    }
}













