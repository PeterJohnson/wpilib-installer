using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wpilib.Installer;

internal sealed class LinuxSandboxReviewWindow : Window
{
    public LinuxSandboxReviewWindow(JsonObject plan, string? report)
    {
        Title = T("Enable application sandbox");
        Width = 700;
        Height = 500;
        MinWidth = 560;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var content = new StackPanel { Spacing = 16 };
        void Paragraph(string text) =>
            content.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        Paragraph(
            T(
                "Allow these installed applications to use their Chromium sandbox on this Linux system. Your desktop will ask an administrator to authorize the change."
            )
        );
        foreach (var app in plan["applications"]!.AsArray())
            Paragraph(F("{0}\n{1}", Files.Text(app!["name"]), Files.Text(app["executable"])));
        Paragraph(
            T(
                "The permission applies to these exact executable paths, including future updates and reinstalls at the same paths. Restart any open applications afterward."
            )
        );
        Paragraph(F("Administrator policy file: {0}", Files.Text(plan["suggested_path"])));
        var policy = new TextBox
        {
            Text = Files.Text(plan["policy"]),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
        };
        AutomationProperties.SetName(policy, T("Application sandbox policy"));
        content.Children.Add(new Expander { Header = T("Policy details"), Content = policy });
        var scroll = new ScrollViewer { Content = content, Focusable = true };
        AutomationProperties.SetName(scroll, T("Sandbox setup review"));
        var cancel = new Button { Content = T("Not now"), IsCancel = true };
        var apply = new Button { Content = T("Authorize setup…") };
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
            if (report is null)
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
                            Path.ChangeExtension(report, suffix),
                            PngBitmapEncoderOptions.Default
                        );
                    }
                    Capture("sandbox-review.png");
                    Width = MinWidth;
                    Height = MinHeight;
                    await Task.Delay(150);
                    UpdateLayout();
                    Capture("sandbox-review-compact.png");
                    var origin = footer.TranslatePoint(new Point(0, 0), this);
                    Storage.Write(
                        Path.ChangeExtension(report, "sandbox-review-ui.json"),
                        Archive.Canonical(
                            new JsonObject
                            {
                                ["keyboard_accessibility"] = UiAccessibility.Audit(
                                    this,
                                    new Control[] { scroll, cancel, apply }
                                ),
                                ["footer_visible"] =
                                    origin is Point point
                                    && point.Y >= 0
                                    && point.Y + footer.Bounds.Height <= Bounds.Height,
                                ["applications"] = plan["applications"]!.DeepClone(),
                                ["authorization_requested"] = false,
                            }
                        )
                    );
                    Close(false);
                },
                TimeSpan.FromMilliseconds(250)
            );
        };
    }
}
