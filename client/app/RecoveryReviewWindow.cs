using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wpilib.Installer;

/// <summary>Review verified recovery and any required application shutdown.</summary>
internal sealed class RecoveryReviewWindow : Window
{
    readonly CheckBox closeApplications;
    readonly JsonArray running;
    public List<string> CloseApplications =>
        closeApplications.IsChecked == true
            ? running.Select(entry => Files.Text(entry!["token"])).ToList()
            : [];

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
            "rollback" => T(
                "Restore the installation to its verified state before this operation. The manager will first preserve the interrupted files in a recovery archive beside the installation. Unrelated user files stay in place. You can review and retry the package change after recovery."
            ),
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
        running = plan["running_applications"]?.AsArray() ?? new JsonArray();
        if (running.Count > 0)
        {
            content.Children.Add(
                new TextBlock
                {
                    Text = T("Save your work in these applications before continuing."),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
            foreach (var application in running)
                content.Children.Add(
                    new TextBlock
                    {
                        Text = F(
                            "{0} (process {1})",
                            Files.Text(application!["name"]),
                            application["pid"]
                        ),
                        TextWrapping = TextWrapping.Wrap,
                    }
                );
        }
        closeApplications = new CheckBox
        {
            Content = new TextBlock
            {
                Text = T("Close the listed applications before restoring files."),
                TextWrapping = TextWrapping.Wrap,
            },
            IsChecked = false,
            IsVisible = running.Count > 0,
        };
        AutomationProperties.SetName(
            closeApplications,
            T("Close the listed applications before restoring files.")
        );
        content.Children.Add(closeApplications);
        var storage = plan["storage"]?.AsObject();
        bool enoughSpace = storage?["sufficient"]?.GetValue<bool>() ?? true;
        if (storage is not null)
        {
            foreach (var volume in storage["filesystems"]!.AsArray())
                content.Children.Add(
                    new TextBlock
                    {
                        Text = F(
                            "{0}: approximately {1} more needed; {2} available.",
                            Files.Text(volume!["path"]),
                            DiskSpace.Display(volume["required_bytes"]!.GetValue<long>()),
                            DiskSpace.Display(volume["available_bytes"]!.GetValue<long>())
                        ),
                        TextWrapping = TextWrapping.Wrap,
                    }
                );
            if (!enoughSpace)
                content.Children.Add(
                    new TextBlock
                    {
                        Text = T("Free space before restoring the installation."),
                        TextWrapping = TextWrapping.Wrap,
                    }
                );
        }
        bool Ready() =>
            available && enoughSpace && (running.Count == 0 || closeApplications.IsChecked == true);
        var scroll = new ScrollViewer { Content = content, Focusable = true };
        AutomationProperties.SetName(scroll, T("Recovery evidence and consequences"));
        var apply = new Button
        {
            Content =
                action == "rollback" ? T("Restore previous installation")
                : action == "discard" ? T("Clear saved operation")
                : T("Finish saving installation"),
            IsEnabled = Ready(),
        };
        closeApplications.IsCheckedChanged += (_, _) => apply.IsEnabled = Ready();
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
                    bool consentEnablesApply = running.Count == 0;
                    if (running.Count > 0)
                    {
                        closeApplications.IsChecked = true;
                        await System.Threading.Tasks.Task.Delay(100);
                        consentEnablesApply = apply.IsEnabled;
                        Capture("recovery-review-shutdown.png");
                        closeApplications.IsChecked = false;
                    }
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
                                    new Control[] { scroll, closeApplications, cancel, apply }
                                ),
                                ["apply_enabled"] = apply.IsEnabled,
                                ["running_applications"] = running.Count,
                                ["shutdown_consent_initially_unchecked"] =
                                    closeApplications.IsChecked != true,
                                ["storage_sufficient"] = enoughSpace,
                                ["shutdown_consent_enables_apply"] = consentEnablesApply,
                                ["footer_visible"] =
                                    origin is Point point
                                    && point.Y >= 0
                                    && point.Y + footer.Bounds.Height <= Bounds.Height,
                            }
                        )
                    );
                    // Report mode defaults to review only; explicit recovery consent is required.
                    Close(confirmed && Ready());
                },
                TimeSpan.FromMilliseconds(250)
            );
        };
    }
}
