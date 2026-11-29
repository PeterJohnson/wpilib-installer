using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wpilib.Installer;

/// <summary>Review local payload removal independently of package/license approval.</summary>
internal sealed class CacheCleanupReviewWindow : Window
{
    public CacheCleanupReviewWindow(JsonObject plan, bool confirmed, string? testReport)
    {
        Title = T("Review download cache cleanup");
        Width = 740;
        Height = 620;
        MinWidth = 600;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var files = plan["files"]!.AsArray();
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(
            new TextBlock
            {
                Text = Files.Text(plan["installation"]),
                TextWrapping = TextWrapping.Wrap,
            }
        );
        content.Children.Add(
            new TextBlock
            {
                Text = F(
                    "{0} cached file(s), {1} of file contents. Actual disk space recovered may differ.",
                    files.Count,
                    DiskSpace.Display(plan["selected_cache_bytes"]!.GetValue<long>())
                ),
                TextWrapping = TextWrapping.Wrap,
            }
        );
        content.Children.Add(
            new TextBlock { Text = T(CacheCleanup.Consequence), TextWrapping = TextWrapping.Wrap }
        );
        // Keep very large caches usable in the GUI. The CLI plan lists every file;
        // its fingerprint binds the complete selection, including undisplayed rows.
        foreach (var file in files.Take(200))
        {
            content.Children.Add(
                new TextBlock
                {
                    Text = F("{0}: {1}", Files.Text(file!["kind"]), Files.Text(file["path"])),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        }
        if (files.Count > 200)
        {
            content.Children.Add(
                new TextBlock
                {
                    Text = F(
                        "And {0} more cache files. The CLI cleanup plan lists every path.",
                        files.Count - 200
                    ),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        }
        var acceptance = new CheckBox
        {
            Content = new TextBlock
            {
                Text = T("I understand that offline reinstall may need the original downloads."),
                TextWrapping = TextWrapping.Wrap,
            },
            IsChecked = confirmed,
        };
        AutomationProperties.SetName(
            acceptance,
            T("Confirm loss of cached offline reinstall files")
        );
        var apply = new Button { Content = T("Remove cached downloads"), IsEnabled = confirmed };
        var cancel = new Button { Content = T("Cancel"), IsCancel = true };
        acceptance.IsCheckedChanged += (_, _) => apply.IsEnabled = acceptance.IsChecked == true;
        apply.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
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
        var scroll = new ScrollViewer { Content = content, Focusable = true };
        AutomationProperties.SetName(scroll, T("Cache files and offline reinstall consequences"));
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        var footer = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                acceptance,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 12,
                    Children = { cancel, apply },
                },
            },
        };
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        Content = grid;
        Opened += (_, _) =>
        {
            cancel.Focus();
            if (testReport is null)
            {
                return;
            }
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
                    Capture("cleanup-review.png");
                    Width = MinWidth;
                    Height = MinHeight;
                    await System.Threading.Tasks.Task.Delay(150);
                    UpdateLayout();
                    Capture("cleanup-review-compact.png");
                    var origin = footer.TranslatePoint(new Point(0, 0), this);
                    Storage.Write(
                        Path.ChangeExtension(testReport, "cleanup-review.json"),
                        Archive.Canonical(plan)
                    );
                    Storage.Write(
                        Path.ChangeExtension(testReport, "cleanup-review-ui.json"),
                        Archive.Canonical(
                            new JsonObject
                            {
                                ["keyboard_accessibility"] = UiAccessibility.Audit(
                                    this,
                                    new Control[] { scroll, acceptance, cancel, apply }
                                ),
                                ["apply_enabled"] = apply.IsEnabled,
                                ["confirmed"] = acceptance.IsChecked == true,
                                ["file_count"] = files.Count,
                                ["footer_visible"] =
                                    origin is Point point
                                    && point.Y >= 0
                                    && point.Y + footer.Bounds.Height <= Bounds.Height,
                            }
                        )
                    );
                    // Automated checks may approve only with explicit cleanup consent.
                    Close(confirmed && apply.IsEnabled);
                },
                TimeSpan.FromMilliseconds(250)
            );
        };
    }
}
