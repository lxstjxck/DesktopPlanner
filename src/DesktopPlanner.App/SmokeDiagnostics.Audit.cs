using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopPlanner.Application;
using DesktopPlanner.Domain;
using DesktopPlanner.Infrastructure;
using Microsoft.Data.Sqlite;

namespace DesktopPlanner.App;

internal static partial class SmokeDiagnostics
{
    internal static async Task VerifyResetRacesAsync(string directory)
    {
        using var sqlite = new SqlitePlannerStore(Path.Combine(directory, "reset-races.db"));
        await sqlite.InitializeAsync();
        var store = DispatchProxy.Create<IPlannerStore, PausedStore>();
        var proxy = (PausedStore)(object)store;
        proxy.Inner = sqlite;

        var tracker = new MonthTrackerViewModel(store);
        var extra = new MonthTrackerViewModel(store, "fixture", "#426675");
        var model = new PlannerViewModel(new PlannerService(store), new CalendarViewModel(new CalendarService(store)), tracker);
        await model.LoadAsync();
        await extra.LoadAsync();
        foreach (var title in new[] { "Первый", "Второй", "Третий" })
        {
            model.NewTitle = title;
            await model.AddCommand.ExecuteAsync(null);
        }
        var tasks = model.Todo.ToArray();
        var today = DateTime.Today;

        var read = proxy.Pause(nameof(IPlannerStore.GetHabitDayMarksAsync));
        var order = proxy.Pause(nameof(IPlannerStore.SaveTaskOrderAsync));
        var rename = proxy.Pause(nameof(IPlannerStore.SaveTaskAsync));
        var note = proxy.Pause(nameof(IPlannerStore.SaveNoteChangesAsync));
        var toToday = extra.TodayCommand.ExecuteAsync(null);
        var mark = extra.ToggleDayCommand.ExecuteAsync(today);
        var firstOrder = model.ReorderAsync(tasks[0].Id, tasks[2].Id);
        var secondOrder = model.ReorderAsync(tasks[1].Id, tasks[0].Id);
        var renameTask = model.RenameAsync(tasks[0], "Переименованная задача");
        model.Notes.Text = "Черновик перед сбросом";
        var saveNote = model.Notes.SaveAsync();
        model.Notes.AddPageCommand.Execute(null);
        model.Notes.Text = "Вторая страница перед сбросом";
        var lateNote = model.Notes.SaveAsync();
        var reset = model.ResetDataAsync([tracker, extra]);

        void VerifyWaiting()
        {
            if (proxy.ResetStarted || reset.IsCompleted)
                throw new InvalidOperationException("Reset began while a pending mutation could still reach SQLite");
        }

        try
        {
            if (!read.Entered || !order.Entered || !rename.Entered || !note.Entered)
                throw new InvalidOperationException("The deterministic fixture did not hold all four store calls");
            VerifyWaiting();
            rename.Release.TrySetResult();
            if (!await renameTask) throw new InvalidOperationException("The queued rename failed");
            VerifyWaiting();
            order.Release.TrySetResult();
            await Task.WhenAll(firstOrder, secondOrder);
            model.EnsureWritesSucceeded();
            if (order.CallCount != 2 || !(await sqlite.GetTasksAsync()).Select(t => t.Id)
                .SequenceEqual(new[] { tasks[2].Id, tasks[0].Id, tasks[1].Id }))
                throw new InvalidOperationException("Two queued reorders did not persist in submission order");
            VerifyWaiting();
            read.Release.TrySetResult();
            await Task.WhenAll(toToday, mark);
            if ((await sqlite.GetHabitDayMarksAsync("fixture", today, today.AddDays(1))).Count != 1)
                throw new InvalidOperationException("The mark queued behind the tracker read did not write");
            VerifyWaiting();
            note.Release.TrySetResult();
            await Task.WhenAll(saveNote, lateNote, reset);
            await model.Notes.SaveAsync();

            var notes = await sqlite.GetNotePagesAsync();
            if (!proxy.ResetStarted || (await sqlite.GetTasksAsync()).Count != 0
                || (await sqlite.GetHabitDayMarksAsync("fixture", today, today.AddDays(1))).Count != 0
                || notes.Pages.Count != 1 || notes.Pages[0].Text.Length != 0
                || model.Notes.ActivePageId != notes.ActivePageId || extra.Days.Any(day => day.MarkColor is not null))
                throw new InvalidOperationException("A queued write restored data after the transactional reset");
        }
        finally
        {
            foreach (var pause in new[] { read, order, rename, note }) pause.Release.TrySetResult();
            await Task.WhenAll(toToday, mark, firstOrder, secondOrder, renameTask, saveNote, lateNote, reset);
        }
        Serilog.Log.Information("Reset race probe passed");
    }

    // Only the named fixture methods pause before reaching the real SQLite store.
    public class PausedStore : DispatchProxy
    {
        internal IPlannerStore Inner { get; set; } = null!;
        internal bool ResetStarted { get; private set; }
        private readonly Dictionary<string, StorePause> pauses = [];

        internal StorePause Pause(string method) => pauses[method] = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(method);
            if (method.Name == nameof(IPlannerStore.ResetDataAsync)) ResetStarted = true;
            if (!pauses.TryGetValue(method.Name, out var pause)) return method.Invoke(Inner, args);
            pause.CallCount++;
            return method.Name == nameof(IPlannerStore.GetHabitDayMarksAsync)
                ? InvokeReadAsync(pause, method, args) : InvokeWriteAsync(pause, method, args);
        }

        private async Task InvokeWriteAsync(StorePause pause, MethodInfo method, object?[]? args)
        {
            await pause.Release.Task;
            await (Task)method.Invoke(Inner, args)!;
        }

        private async Task<List<HabitDayMark>> InvokeReadAsync(StorePause pause, MethodInfo method, object?[]? args)
        {
            await pause.Release.Task;
            return await (Task<List<HabitDayMark>>)method.Invoke(Inner, args)!;
        }
    }

    internal sealed class StorePause
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CallCount { get; set; }
        internal bool Entered => CallCount != 0;
    }

    internal static async Task RunFixtureSqlAsync(string directory, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "planner.db"),
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    internal static async Task CaptureSaveErrorsAsync(WidgetWindow todo, WidgetWindow completed, string directory)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!todo.SaveError.IsVisible || !completed.SaveError.IsVisible
            || todo.SaveError.Text == completed.SaveError.Text)
            throw new InvalidOperationException("Save errors are not visible in their respective widgets");
        SaveWidgetImage(todo, Path.Combine(directory, "todo-save-error.png"));
        SaveWidgetImage(completed, Path.Combine(directory, "completed-save-error.png"));
    }

    internal static async Task CaptureEmptyWidgetsAsync(IEnumerable<WidgetWindow> widgets, string directory)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        foreach (var (type, hint, file) in new[]
        {
            (WidgetType.Todo, "Введите задачу выше и нажмите Enter.", "todo-empty.png"),
            (WidgetType.Notes, "Запишите мысль или план на этой странице.", "notes-empty.png"),
            (WidgetType.Completed, "Здесь появятся завершённые задачи.", "completed-empty.png")
        })
        {
            var widget = widgets.Single(w => w.Layout.WidgetType == type);
            if (!Descendants<TextBlock>(widget).Any(text => text.IsVisible && text.Text == hint))
                throw new InvalidOperationException($"Missing empty-state hint for {type}");
            SaveWidgetImage(widget, Path.Combine(directory, file));
        }
    }

    internal static async Task CaptureTrackerContrastAsync(WidgetWindow widget, MonthTrackerViewModel tracker, string directory)
    {
        var previousColor = tracker.SelectedColorHex;
        try
        {
            foreach (var (hex, file) in new[]
            {
                ("#D8F3FF", "tracker-light-mark.png"),
                ("#382254", "tracker-dark-mark.png"),
                ("#777777", ""),
                ("#40FFFFFF", "")
            })
            {
                tracker.SetColor(hex);
                var day = tracker.Days.Single(d => d.IsToday);
                if (day.MarkBrush is not SolidColorBrush fill || day.NumberBrush is not SolidColorBrush ink)
                    throw new InvalidOperationException($"Invalid tracker brushes for {hex}");
                RequireContrast(ink, fill.Color);
                if (file.Length == 0) continue;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                SaveWidgetImage(widget, Path.Combine(directory, file));
            }
        }
        finally { tracker.SetColor(previousColor); }
    }

    internal static async Task VerifyPopulatedWidgetsAsync(IEnumerable<WidgetWindow> widgets, IPlannerStore store, string directory)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        foreach (var (type, hint) in new[]
        {
            (WidgetType.Todo, "Введите задачу выше и нажмите Enter."),
            (WidgetType.Notes, "Запишите мысль или план на этой странице."),
            (WidgetType.Completed, "Здесь появятся завершённые задачи.")
        })
        {
            var widget = widgets.Single(w => w.Layout.WidgetType == type);
            if (Descendants<TextBlock>(widget).Any(text => text.IsVisible && text.Text == hint))
                throw new InvalidOperationException($"The empty-state hint remained visible for {type}");
        }
        var completed = widgets.Single(w => w.Layout.WidgetType == WidgetType.Completed);
        var task = (await store.GetTasksAsync()).First(t => t.IsCompleted);
        var utc = DateTime.SpecifyKind(task.CompletedAt!.Value, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local);
        if ((DateTime.UtcNow - utc).Duration() > TimeSpan.FromMinutes(2)
            || !Descendants<TextBlock>(completed).Any(text => text.IsVisible && text.Text == local.ToString("dd.MM.yyyy HH:mm")))
            throw new InvalidOperationException("Completed task time did not round-trip as UTC and display as local time");
        SaveWidgetImage(completed, Path.Combine(directory, "completed-local-time.png"));
    }

    internal static async Task VerifyEventEditorAsync(WidgetWindow widget, CalendarEvent item, CalendarViewModel calendar, string directory)
    {
        var week = Find<WeekView>(widget) ?? throw new InvalidOperationException("Calendar view missing");
        var (width, height, scale) = (widget.Width, widget.Height, widget.Body.LayoutTransform);
        week.OpenEditor(item);
        var editor = (EventEditor)week.EditorHost.Content;
        try
        {
            await Task.Delay(210);
            var form = Find<ScrollViewer>(editor) ?? throw new InvalidOperationException("Editor form missing");
            editor.EndDate.BringIntoView();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            SaveWidgetImage(widget, Path.Combine(directory, "event-editor.png"));

            var picker = editor.EndDate;
            picker.IsDropDownOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
            if (popup.Child is not Calendar { IsVisible: true } month
                || Find<CalendarItem>(month) is not { } calendarItem
                || Find<CalendarDayButton>(month) is null)
                throw new InvalidOperationException("The native calendar popup did not open with a day grid");
            SaveWidgetImage(month, Path.Combine(directory, "event-date-popup.png"));
            var header = (Button)calendarItem.Template.FindName("PART_HeaderButton", calendarItem);
            header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (month.DisplayMode != CalendarMode.Year || !Descendants<CalendarButton>(month).Any(period => period.IsVisible))
                throw new InvalidOperationException("Month selection is not visible in year view");
            header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (month.DisplayMode != CalendarMode.Decade)
                throw new InvalidOperationException("Decade navigation failed");
            month.DisplayMode = CalendarMode.Month;
            month.SelectedDate = item.Start.Date.AddDays(1);
            if (picker.SelectedDate != month.SelectedDate)
                throw new InvalidOperationException("The selected day did not reach the date field");
            picker.IsDropDownOpen = false;

            widget.Width = widget.MinWidth;
            widget.Height = widget.MinHeight;
            widget.Body.LayoutTransform = new ScaleTransform(1.75, 1.75);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            form.ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var before = editor.Actions.TranslatePoint(new Point(), editor);
            form.ScrollToBottom();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var after = editor.Actions.TranslatePoint(new Point(), editor);
            var actionSize = editor.Actions.RenderSize;
            if (form.ScrollableHeight <= 0 || form.ViewportHeight < 12 || form.HorizontalOffset != 0
                || before != after || after.X + actionSize.Width > editor.ActualWidth + 0.1
                || after.Y + actionSize.Height > editor.ActualHeight + 0.1)
                throw new InvalidOperationException($"Fixed editor actions clipped at minimum size: editor {editor.RenderSize}, actions {after} {actionSize}, viewport {form.ViewportHeight}");
            editor.EndDate.BringIntoView();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var input = editor.EndDate.TransformToAncestor(form).TransformBounds(new Rect(editor.EndDate.RenderSize));
            if (input.Top < -1 || input.Bottom > form.ViewportHeight + 1)
                throw new InvalidOperationException($"Date field clipped in the scroll viewport: {input}, viewport {form.ViewportHeight}");
            var dateText = (DatePickerTextBox)picker.Template.FindName("PART_TextBox", picker);
            var formatted = new FormattedText(dateText.Text, System.Globalization.CultureInfo.CurrentCulture, dateText.FlowDirection,
                new Typeface(dateText.FontFamily, dateText.FontStyle, dateText.FontWeight, dateText.FontStretch),
                dateText.FontSize, dateText.Foreground, VisualTreeHelper.GetDpi(dateText).PixelsPerDip);
            if (formatted.Width > dateText.ViewportWidth)
                throw new InvalidOperationException($"Date text clipped: {formatted.Width:F1} DIP in {dateText.ViewportWidth:F1} DIP");
            var grip = widget.ResizeThumb.TransformToAncestor(widget).TransformBounds(new Rect(widget.ResizeThumb.RenderSize));
            foreach (var button in editor.Actions.Children.OfType<Button>())
            {
                var bounds = button.TransformToAncestor(widget).TransformBounds(new Rect(button.RenderSize));
                var label = Find<ContentPresenter>(button) ?? throw new InvalidOperationException("Action label missing");
                if (bounds.IntersectsWith(grip) || label.DesiredSize.Width + button.Padding.Left + button.Padding.Right > button.ActualWidth + 0.1)
                    throw new InvalidOperationException($"Action text or hit target clipped: {button.Content}, {bounds}, resize={grip}");
            }
            SaveWidgetImage(widget, Path.Combine(directory, "event-editor-compact.png"));
            Serilog.Log.Information("Event editor probe passed: min 260x180, widget scale 175%, monitor DPI {Dpi}", VisualTreeHelper.GetDpi(widget).PixelsPerInchX);

            editor.StartTime.Text = "99:00";
            ((Button)editor.Actions.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (editor.Error.Text.Length == 0 || editor.Actions.TranslatePoint(new Point(), editor) != before)
                throw new InvalidOperationException("The validation message moved the fixed actions");
            await Task.Delay(200);
            SaveWidgetImage(widget, Path.Combine(directory, "event-editor-error.png"));
            editor.AllDay.IsChecked = true;
            editor.TitleInput.Text = "Тестовое событие на весь день";
            editor.EndDate.SelectedDate = item.Start.Date.AddDays(1);
            ((Button)editor.Actions.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await calendar.WhenIdleAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var saved = calendar.Events.Single(e => e.Id == item.Id);
            if (!saved.IsAllDay || saved.End.Date != item.Start.Date.AddDays(2) || week.EditorHost.Content is not null)
                throw new InvalidOperationException("Fixed Save action did not persist the inclusive all-day range");
        }
        finally
        {
            editor.EndDate.IsDropDownOpen = false;
            week.CloseEditor();
            widget.Width = width;
            widget.Height = height;
            widget.Body.LayoutTransform = scale;
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject source) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
        {
            var child = VisualTreeHelper.GetChild(source, i);
            if (child is T result) yield return result;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
