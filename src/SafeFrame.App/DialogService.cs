using System.IO;
using System.Windows;
using SafeFrame.App.ViewModels;
using SafeFrame.Core.Safety;

namespace SafeFrame.App;

public sealed class DialogService : IDialogService
{
    public Window? Owner { get; set; }

    public bool ShowPreview(RecommendationItem item, SafetyDecision decision, out bool extraRiskConfirmed)
    {
        var dlg = new PreviewDialog(item, decision) { Owner = Owner };
        var ok = dlg.ShowDialog() == true;
        extraRiskConfirmed = ok && dlg.ExtraRiskConfirmed;
        return ok;
    }

    // Default button is "No" so pressing Enter never confirms a change by accident.
    public bool Confirm(string title, string message) =>
        Owner is null
            ? MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes
            : MessageBox.Show(Owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    public string? PickExecutable(string? initialDirectory, string title)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = title,
            Filter = "Programs (*.exe)|*.exe",
            CheckFileExists = true,
            DereferenceLinks = true,
            Multiselect = false,
        };
        if (initialDirectory is not null && Directory.Exists(initialDirectory)) dlg.InitialDirectory = initialDirectory;
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }

    public void Info(string title, string message)
    {
        if (Owner is null) MessageBox.Show(message, title);
        else MessageBox.Show(Owner, message, title);
    }
}
