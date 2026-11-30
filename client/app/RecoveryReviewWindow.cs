using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wpilib.Installer;

/// <summary>Consent to local bookkeeping recovery, never to a replacement package plan.</summary>
internal sealed class RecoveryReviewWindow : Window
{
    public RecoveryReviewWindow(JsonObject plan, bool confirmed, string? testReport)
    {
        Title = T("Review interrupted operation");
        Width = 740;
        Height = 520;
        MinWidth = 600;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var action = Files.Text(plan["action"]);
        bool available = plan["can_recover"]!.GetValue<bool>();
        var explanation = action switch
        {
            "finish" => T(
                "Package changes completed and their saved evidence matches the installation. Finish saving the staged maintenance files and manager state. No packages will be downloaded or changed."
            ),
            "discard" when Files.Text(plan["phase"]) == "original-intact" => T(
                "The installation matches its verified pre-operation snapshot. Clear the saved operation record without changing installed files."
            ),
            "discard" => T(
                "Package changes did not start and the installation still matches its original files. Clear the saved preparation record so you can review a new operation."
            ),
            _ => T(
                "Completion cannot be proven. Keep this installation and its saved operation record for repair. Do not delete them or retry package changes. Open details for the verification result."
            ),
        };
        var content = new StackPanel
        {
            Spacing = 16,
            Children =
            {
                new TextBlock
                {
                    Text = Files.Text(plan["installation"]),
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock
                {
                    Text = F("Interrupted operation: {0}", Files.Text(plan["operation"])),
                    TextWrapping = TextWrapping.Wrap,
                },
                new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap },
            },
        };
        var scroll = new ScrollViewer { Content = content, Focusable = true };
        AutomationProperties.SetName(scroll, T("Recovery evidence and consequences"));
        var apply = new Button
        {
            Content =
                action == "discard" ? T("Clear saved operation") : T("Finish saving installation"),
            IsEnabled = available,
        };
        var cancel = new Button { Content = T("Close"), IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        apply.Click += (_, _) => Close(true);
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 12,
            Children = { cancel, apply },
        };
        var grid = new Grid
        {
            Margin = new Thickness(24),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 16,
        };
        grid.Children.Add(
            new TextBlock
            {
                Text = Title,
                FontSize = 24,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            }
        );
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        Content = grid;
        Opened += (_, _) =>
        {
            cancel.Focus();
            if (testReport is null)
                return;
            DispatcherTimer.RunOnce(
                async () =>
                {
                    void Capture(string suffix)
                    {
                        using var bitmap = new RenderTargetBitmap(
                            new PixelSize((int)Bounds.Width, (int)Bounds.Height),
                            new Vector(96, 96)
                        );
                        bitmap.Render(this);
                        bitmap.Save(
                            Path.ChangeExtension(testReport, suffix),
                            PngBitmapEncoderOptions.Default
                        );
                    }
                    Capture("recovery-review.png");
                    Width = MinWidth;
                    Height = MinHeight;
                    await System.Threading.Tasks.Task.Delay(150);
                    UpdateLayout();
                    Capture("recovery-review-compact.png");
                    var origin = footer.TranslatePoint(new Point(0, 0), this);
                    Storage.Write(
                        Path.ChangeExtension(testReport, "recovery-review.json"),
                        Archive.Canonical(plan)
                    );
                    Storage.Write(
                        Path.ChangeExtension(testReport, "recovery-review-ui.json"),
                        Archive.Canonical(
                            new JsonObject
                            {
                                ["keyboard_accessibility"] = UiAccessibility.Audit(
                                    this,
                                    new Control[] { scroll, cancel, apply }
                                ),
                                ["apply_enabled"] = apply.IsEnabled,
                                ["footer_visible"] =
                                    origin is Point point
                                    && point.Y >= 0
                                    && point.Y + footer.Bounds.Height <= Bounds.Height,
                            }
                        )
                    );
                    // Report mode defaults to review only; explicit recovery consent is required.
                    Close(confirmed && available);
                },
                TimeSpan.FromMilliseconds(250)
            );
        };
    }
}
