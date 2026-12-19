using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class StartupFailureView : UserControl
{
    internal StartupFailureView(StartupFailure failure, Action close)
    {
        InitializeComponent();
        StartupFailureTitle.Text = failure.Title;
        StartupFailureAdvice.Text = failure.Advice;
        StartupFailureDetails.Text = failure.Details;
        CloseStartupButton.Click += (_, _) => close();
        Loaded += (_, _) => CloseStartupButton.Focus(FocusState.Programmatic);
    }
}
