using System.Windows;

namespace LocalLink.Desktop;

public partial class CallPopupWindow : Window
{
    public CallPopupWindow()
    {
        InitializeComponent();
        PositionAtBottomRight();
    }

    private void PositionAtBottomRight()
    {
        var work = SystemParameters.WorkArea;
        Width = Math.Min(360, Math.Max(260, work.Width - 24));
        Left = work.Right - Width - 16;
        Top = work.Bottom - Height - 16;
    }

    public void UpdateAlert(CallAlert alert)
    {
        PositionAtBottomRight();
        StateText.Text = alert.State switch
        {
            "RINGING" => "INCOMING CALL",
            "OFFHOOK" => "CALL IN PROGRESS",
            _ => "CALL ENDED"
        };
        CallerText.Text = alert.DisplayCaller;
        SubText.Text = $"Phone call • {alert.TimeText}";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Hide();
}
