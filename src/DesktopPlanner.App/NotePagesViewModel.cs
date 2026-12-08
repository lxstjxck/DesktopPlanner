using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DesktopPlanner.Application;
using DesktopPlanner.Domain;

namespace DesktopPlanner.App;

public sealed class NotePagesViewModel : ObservableObject
{
    private readonly PlannerService service;
    private readonly SemaphoreSlim saveGate = new(1, 1);
    private List<NotePage> pages = [];
    private int index;
    private readonly Dictionary<Guid, string> dirtyText = [];
    private long structureRevision, savedStructureRevision;
    private Guid savedActivePage;

    public NotePagesViewModel(PlannerService service)
    {
        this.service = service;
        PreviousCommand = new RelayCommand(() => Move(-1), () => CanMove(-1));
        NextCommand = new RelayCommand(() => Move(1), () => CanMove(1));
        AddPageCommand = new RelayCommand(AddPage);
    }

    public IRelayCommand PreviousCommand { get; }
    public IRelayCommand NextCommand { get; }
    public IRelayCommand AddPageCommand { get; }
    public Guid ActivePageId => pages[index].Id;
    public string PagePosition => $"Страница {index + 1} из {pages.Count}";
    public bool CanDelete => pages.Count > 1;
    public IReadOnlyList<bool> PageIndicators
    {
        get
        {
            var start = Math.Clamp(index - 1, 0, Math.Max(0, pages.Count - 3));
            return Enumerable.Range(start, Math.Min(pages.Count, 3)).Select(pageIndex => pageIndex == index).ToArray();
        }
    }

    public string Text
    {
        get => pages.Count == 0 ? "" : pages[index].Text;
        set
        {
            if (pages.Count == 0 || Text == value) return;
            pages[index] = pages[index] with { Text = value };
            dirtyText[ActivePageId] = value;
            OnPropertyChanged();
            MarkChanged();
        }
    }

    public event Action? Changed;
    // Raised before the editor binding receives the new page, so the view can animate the outgoing text.
    public event Action<int>? PageChanged;

    internal async Task LoadAsync()
    {
        var state = await service.GetNotePagesAsync();
        pages = state.Pages.ToList();
        index = pages.FindIndex(page => page.Id == state.ActivePageId);
        savedActivePage = state.ActivePageId;
        dirtyText.Clear();
        savedStructureRevision = structureRevision;
        NotifyPageChanged(0);
    }

    internal bool Move(int direction)
    {
        if (!CanMove(direction)) return false;
        index += direction;
        NotifyPageChanged(direction);
        MarkChanged();
        return true;
    }

    private bool CanMove(int direction) => index + direction >= 0 && index + direction < pages.Count;

    private void AddPage()
    {
        index++;
        pages.Insert(index, new NotePage(Guid.NewGuid(), index, ""));
        structureRevision++;
        NotifyPageChanged(1);
        MarkChanged();
    }

    internal void DeletePage(Guid id)
    {
        if (!CanDelete || id != ActivePageId) return;
        pages.RemoveAt(index);
        dirtyText.Remove(id);
        structureRevision++;
        var direction = index < pages.Count ? 1 : -1;
        index = Math.Min(index, pages.Count - 1);
        NotifyPageChanged(direction);
        MarkChanged();
    }

    internal async Task SaveAsync()
    {
        await saveGate.WaitAsync();
        try
        {
            if (pages.Count == 0) return;
            var active = ActivePageId;
            var structure = structureRevision;
            if (structure == savedStructureRevision && dirtyText.Count == 0 && active == savedActivePage) return;

            var text = new Dictionary<Guid, string>(dirtyText);
            if (structure != savedStructureRevision)
            {
                var snapshot = pages.Select((page, position) => page with { Position = position }).ToArray();
                await service.SaveNotePagesAsync(new NotePagesState(snapshot, active));
                savedStructureRevision = structure;
            }
            else
                await service.SaveNoteChangesAsync(text, active == savedActivePage ? null : active);

            savedActivePage = active;
            foreach (var (id, saved) in text)
                if (dirtyText.TryGetValue(id, out var current) && current == saved) dirtyText.Remove(id);
        }
        finally { saveGate.Release(); }
    }

    internal async Task ResetAsync()
    {
        await saveGate.WaitAsync();
        try
        {
            var page = await service.ResetDataAsync();
            pages = [page];
            index = 0;
            dirtyText.Clear();
            savedActivePage = page.Id;
            savedStructureRevision = structureRevision;
            NotifyPageChanged(0);
        }
        finally { saveGate.Release(); }
    }

    private void NotifyPageChanged(int direction)
    {
        PageChanged?.Invoke(direction);
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(PagePosition));
        OnPropertyChanged(nameof(PageIndicators));
        OnPropertyChanged(nameof(CanDelete));
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
    }

    private void MarkChanged()
    {
        Changed?.Invoke();
    }
}
