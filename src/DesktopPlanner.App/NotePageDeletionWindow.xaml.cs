using System.Windows;
using System.Windows.Input;

namespace DesktopPlanner.App;

internal partial class NotePageDeletionWindow : Window
{
    internal NotePageDeletionWindow()
    {
        InitializeComponent();
        SetResourceReference(BackgroundProperty, "DialogBackground");
        ContentRendered += (_, _) => { Activate(); CancelButton.Focus(); };
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => DialogResult = false;
    private void DeleteClicked(object sender, RoutedEventArgs e) => DialogResult = true;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DialogResult = false;
    }
}
