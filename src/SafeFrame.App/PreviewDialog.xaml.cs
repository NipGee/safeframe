using System.Windows;
using System.Windows.Media;
using SafeFrame.App.ViewModels;
using SafeFrame.Core.Safety;

namespace SafeFrame.App;

public partial class PreviewDialog : Window
{
    private readonly SafetyDecision _decision;

    public PreviewDialog(RecommendationItem item, SafetyDecision decision)
    {
        InitializeComponent();
        _decision = decision;
        var r = item.Model;
        TitleText.Text = r.Title;
        RiskText.Text = item.RiskLabel;
        ImpactText.Text = item.ImpactLabel + " (not measured)";
        ChangesGrid.ItemsSource = r.ProposedChanges;
        WhyText.Text = r.Explanation;
        AffectedText.Text = r.AffectedAreas;
        UndoText.Text = r.ReversalMethod;
        TechText.Text = r.TechnicalDetail ?? "";
        TechText.Visibility = string.IsNullOrEmpty(r.TechnicalDetail) ? Visibility.Collapsed : Visibility.Visible;
        DecisionText.Text = decision.Reason;

        switch (decision.Verdict)
        {
            case SafetyVerdict.Blocked:
                DecisionBox.Background = (Brush)FindResource("WarnBack");
                ApplyButton.IsEnabled = false;
                ApplyButton.Content = "Can't apply";
                break;
            case SafetyVerdict.RequiresExtraConfirmation:
                DecisionBox.Background = (Brush)FindResource("WarnBack");
                ExtraConfirm.Visibility = Visibility.Visible;
                ApplyButton.IsEnabled = false;
                break;
        }
    }

    public bool ExtraRiskConfirmed => ExtraConfirm.IsChecked == true;

    private void ExtraConfirm_Changed(object sender, RoutedEventArgs e) =>
        ApplyButton.IsEnabled = _decision.Verdict == SafetyVerdict.RequiresExtraConfirmation && ExtraRiskConfirmed;

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!_decision.CanProceed) return;
        DialogResult = true;
    }
}
