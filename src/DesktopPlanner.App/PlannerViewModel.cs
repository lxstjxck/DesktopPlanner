using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DesktopPlanner.Application;
using DesktopPlanner.Domain;
namespace DesktopPlanner.App;

public sealed class PlannerViewModel : ObservableObject
{
    private readonly PlannerService service;
    public CalendarViewModel Calendar { get; }
    public MonthTrackerViewModel MonthTracker { get; }
    public NotePagesViewModel Notes { get; }
    private string newTitle = "";
    private readonly Dictionary<(WidgetType Widget, string Operation, Guid? Item), string> saveErrors = [];
    private readonly HashSet<Task> pending = [];
    private readonly HashSet<Task> pendingRenames = [];
    internal bool WritesPending => pending.Count != 0 || pendingRenames.Count != 0;
    private readonly SemaphoreSlim reorderGate = new(1, 1);
    public ObservableCollection<TaskItem> Todo { get; } = [];
    public ObservableCollection<TaskItem> Completed { get; } = [];
    public string NewTitle { get => newTitle; set => SetProperty(ref newTitle, value); }
    public bool HasTodoSaveError => TodoSaveError is not null;
    public bool HasCompletedSaveError => CompletedSaveError is not null;
    public string? TodoSaveError => GetSaveError(WidgetType.Todo);
    public string? CompletedSaveError => GetSaveError(WidgetType.Completed);
    public IAsyncRelayCommand AddCommand { get; }
    public IAsyncRelayCommand<TaskItem> CompleteCommand { get; }
    public IAsyncRelayCommand<TaskItem> RestoreCommand { get; }
    public IAsyncRelayCommand<TaskItem> DeleteCommand { get; }
    public IAsyncRelayCommand<TaskItem> ShowInCalendarCommand { get; }
    public PlannerViewModel(PlannerService service, CalendarViewModel calendar, MonthTrackerViewModel monthTracker)
    {
        this.service = service; Calendar = calendar; MonthTracker = monthTracker; Calendar.CalendarChanged += RefreshAsync;
        Notes = new NotePagesViewModel(service);
        AddCommand = new AsyncRelayCommand(() => TrackAsync(async () =>
        {
            var title = NewTitle;
            if (string.IsNullOrWhiteSpace(title)) return;
            await SaveAsync(WidgetType.Todo, "добавить задачу", null, async () =>
            {
                await service.AddAsync(title);
                if (NewTitle == title) NewTitle = "";
            });
        }));
        CompleteCommand = new AsyncRelayCommand<TaskItem>(t => Mutate(t, WidgetType.Todo, "завершить задачу", service.CompleteAsync));
        RestoreCommand = new AsyncRelayCommand<TaskItem>(t => Mutate(t, WidgetType.Completed, "вернуть задачу", service.RestoreAsync));
        DeleteCommand = new AsyncRelayCommand<TaskItem>(t => Mutate(t, t?.IsCompleted == true ? WidgetType.Completed : WidgetType.Todo,
            "удалить задачу", service.DeleteAsync, deleting: true));
        ShowInCalendarCommand = new AsyncRelayCommand<TaskItem>(task => TrackAsync(async () =>
        {
            try
            {
                if (task is null) return;
                var current = (await service.GetTasksAsync()).FirstOrDefault(t => t.Id == task.Id);
                if (current?.CalendarEventId is null || current.ScheduledStart is null || current.IsCompleted)
                { await RefreshAsync(); return; }
                await Calendar.ShowTaskAsync(current);
            }
            catch (Exception ex) { Serilog.Log.Error(ex, "Unable to show task in calendar"); }
        }), task => task?.CalendarEventId is not null && task.ScheduledStart is not null && !task.IsCompleted);
    }

    public async Task LoadAsync() { await Notes.LoadAsync(); await RefreshAsync(); await Calendar.LoadAsync(); await MonthTracker.LoadAsync(); }

    // The dispatcher disables input before calling this barrier.
    internal async Task DrainAsync(IEnumerable<MonthTrackerViewModel> trackers)
    {
        await FinishRenamesAsync();
        while (pending.Count > 0)
        {
            await Task.WhenAll(pending.ToArray());
            // A waiter's dispatcher continuation can run before the queue's cleanup continuation.
            pending.RemoveWhere(task => task.IsCompleted);
        }
        await Calendar.WhenIdleAsync();
        foreach (var tracker in trackers) await tracker.WhenIdleAsync();
    }

    internal async Task ResetDataAsync(IEnumerable<MonthTrackerViewModel> trackers)
    {
        await DrainAsync(trackers);
        await Notes.ResetAsync();
        Todo.Clear(); Completed.Clear(); NewTitle = "";
        Calendar.ClearAfterReset();
        foreach (var tracker in trackers) tracker.ClearAfterReset();
        saveErrors.Clear();
        NotifySaveErrors();
    }

    internal void EnsureWritesSucceeded()
    {
        if (saveErrors.Count != 0)
            throw new InvalidOperationException("Повторите действия с ошибками в виджетах задач.");
    }

    private Task Mutate(TaskItem? task, WidgetType widget, string operation, Func<TaskItem, Task> write, bool deleting = false)
        => task is null ? Task.CompletedTask : TrackAsync(() => SaveAsync(widget, operation, task.Id,
            () => write(CopyTask(task)), refreshCalendar: true, deleting: deleting));

    private async Task<bool> SaveAsync(WidgetType widget, string operation, Guid? id, Func<Task> write,
        bool refreshCalendar = false, bool deleting = false)
    {
        var key = (widget, operation, id);
        try { await write(); }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Planner write failed");
            saveErrors[key] = $"Не удалось {operation}. Повторите действие.";
            NotifySaveErrors();
            return false;
        }

        if (deleting)
        {
            foreach (var obsolete in saveErrors.Keys.Where(error => error.Item == id).ToArray())
                saveErrors.Remove(obsolete);
        }
        else saveErrors.Remove(key);
        NotifySaveErrors();

        try
        {
            await RefreshAsync();
            if (refreshCalendar) await Calendar.RefreshAsync();
        }
        catch (Exception ex) { Serilog.Log.Error(ex, "Unable to refresh tasks after a successful write"); }
        return true;
    }

    private string? GetSaveError(WidgetType widget)
        => saveErrors.FirstOrDefault(error => error.Key.Widget == widget).Value;

    private void NotifySaveErrors()
    {
        OnPropertyChanged(nameof(TodoSaveError));
        OnPropertyChanged(nameof(CompletedSaveError));
        OnPropertyChanged(nameof(HasTodoSaveError));
        OnPropertyChanged(nameof(HasCompletedSaveError));
    }

    private async Task TrackAsync(Func<Task> action)
    {
        var write = action();
        pending.Add(write);
        try { await write; }
        finally { pending.Remove(write); }
    }

    public async Task<bool> RenameAsync(TaskItem task, string title)
    {
        var write = SaveAsync(WidgetType.Todo, "переименовать задачу", task.Id,
            () => service.RenameAsync(CopyTask(task), title), refreshCalendar: true);
        pendingRenames.Add(write);
        try { return await write; }
        finally { pendingRenames.Remove(write); }
    }

    internal Task FinishRenamesAsync() => Task.WhenAll(pendingRenames.ToArray());

    public Task ReorderAsync(Guid source, Guid target) => TrackAsync(async () =>
    {
        await reorderGate.WaitAsync();
        try
        {
            var ids = Todo.Select(t => t.Id).ToList();
            var index = ids.IndexOf(target);
            if (source == target || index < 0 || !ids.Remove(source)) return;
            ids.Insert(index, source);
            await SaveAsync(WidgetType.Todo, "изменить порядок задач", null, () => service.ReorderAsync(ids));
        }
        finally { reorderGate.Release(); }
    });

    private static TaskItem CopyTask(TaskItem task) => new()
    {
        Id = task.Id, Title = task.Title, IsCompleted = task.IsCompleted, CompletedAt = task.CompletedAt,
        CreatedAt = task.CreatedAt, UpdatedAt = task.UpdatedAt, Order = task.Order,
        CalendarEventId = task.CalendarEventId, ScheduledStart = task.ScheduledStart, ScheduledEnd = task.ScheduledEnd
    };

    private async Task RefreshAsync()
    {
        var tasks = await service.GetTasksAsync();
        Todo.Clear(); Completed.Clear();
        foreach (var task in tasks.Where(t => !t.IsCompleted)) Todo.Add(task);
        foreach (var task in tasks.Where(t => t.IsCompleted).OrderByDescending(t => t.CompletedAt)) Completed.Add(task);
    }
}


