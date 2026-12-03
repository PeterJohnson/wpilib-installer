using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wpilib.Installer;

internal sealed class OperationReviewWindow : Window
{
    readonly CheckBox acceptance;
    public bool AcceptLicenses => acceptance.IsChecked == true;
    readonly CheckBox closeApplications;
    readonly JsonArray running;
    public List<string> CloseApplications =>
        closeApplications.IsChecked == true
            ? running.Select(p => Files.Text(p!["token"])).ToList()
            : [];

    public OperationReviewWindow(JsonObject plan, bool accepted, string? testReport)
    {
        var operation = Files.Text(plan["operation"]);
        bool removal = operation is "remove" or "uninstall";
        Title = removal ? T("Review package removal") : T("Review package changes");
        Width = 740;
        Height = 620;
        MinWidth = 600;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var changes = new StackPanel { Spacing = 10 };
        AutomationProperties.SetName(changes, T("Package changes including required dependencies"));
        foreach (var row in plan["changes"]!.AsArray())
        {
            var action = Files.Text(row!["action"]);
            var label = action switch
            {
                "install" => T("Install"),
                "update" => T("Update"),
                "remove" => T("Remove"),
                _ => T("Keep"),
            };
            var version =
                action == "update"
                    ? F("{0} → {1}", Files.Text(row["installed"]), Files.Text(row["available"]))
                    : Files.Text(row["available"] ?? row["installed"]);
            changes.Children.Add(
                new TextBlock
                {
                    Text = F("{0}: {1} ({2})", label, Files.Text(row["name"]), version),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        }
        running = plan["running_applications"]?.AsArray() ?? new JsonArray();
        if (running.Count > 0)
        {
            changes.Children.Insert(
                0,
                new TextBlock
                {
                    Text = T(
                        "These applications are using packages that will change. Save your work before continuing."
                    ),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
            foreach (var application in running.Reverse())
            {
                changes.Children.Insert(
                    1,
                    new TextBlock
                    {
                        Text = F(
                            "{0} (process {1})",
                            Files.Text(application!["name"]),
                            application["pid"]
                        ),
                        TextWrapping = TextWrapping.Wrap,
                        FontWeight = FontWeight.SemiBold,
                    }
                );
            }
        }
        var payload = plan["selected_payload_bytes"]!.GetValue<long>();
        var size = plan["payload_sizes_complete"]!.GetValue<bool>()
            ? F(
                "Selected package contents: {0:N1} MiB. Temporary working space is additional.",
                payload / (1024.0 * 1024)
            )
            : T("The catalog does not include complete package sizes.");
        var storage = plan["storage"]?.AsObject();
        var storageReady = storage?["sufficient"]?.GetValue<bool>() ?? true;
        if (storage is not null)
        {
            size = string.Join(
                Environment.NewLine,
                storage["filesystems"]!
                    .AsArray()
                    .Select(volume =>
                        F(
                            "{0}: approximately {1} more needed; {2} available.",
                            Files.Text(volume!["path"]),
                            DiskSpace.Display(volume["required_bytes"]!.GetValue<long>()),
                            DiskSpace.Display(volume["available_bytes"]!.GetValue<long>())
                        )
                    )
            );
            size +=
                Environment.NewLine
                + (
                    storageReady
                        ? T(
                            "Includes working-space allowances. Free space is checked again before applying changes."
                        )
                        : T("Free space or choose another location before applying changes.")
                );
        }
        var prerequisites = plan["archive_prerequisites"];
        var archivesReady = prerequisites?["ready"]?.GetValue<bool>() ?? true;
        foreach (var row in prerequisites?["downloads"]?.AsArray() ?? new JsonArray())
            changes.Children.Add(
                new TextBlock
                {
                    Text =
                        Files.Text(row!["status"]) == "download online"
                            ? F(
                                "Download {0} ({1}) from {2}",
                                Files.Text(row["download_name"]),
                                DiskSpace.Display(row["size"]!.GetValue<long>()),
                                new Uri(Files.Text(row["url"])).Host
                            )
                            : F(
                                "{0}: {1}",
                                Files.Text(row!["download_name"]),
                                Files.Text(row["status"])
                            ),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        if (!archivesReady)
            changes.Children.Add(
                new TextBlock
                {
                    Text = T(
                        "Return to the package source to enable downloads or choose the required archives. Replace any corrupt files before continuing."
                    ),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        changes.Children.Add(new TextBlock { Text = size, TextWrapping = TextWrapping.Wrap });
        acceptance = new CheckBox
        {
            Content = new TextBlock
            {
                Text = T("I have reviewed and accept the selected packages’ licenses."),
                TextWrapping = TextWrapping.Wrap,
            },
            IsChecked = accepted,
            IsVisible = !removal,
        };
        closeApplications = new CheckBox
        {
            Content = new TextBlock
            {
                Text = T("Close the listed applications before continuing."),
                TextWrapping = TextWrapping.Wrap,
            },
            IsChecked = false,
            IsVisible = running.Count > 0,
        };
        AutomationProperties.SetName(
            closeApplications,
            T("Close the listed applications before continuing.")
        );
        bool Ready() =>
            storageReady
            && archivesReady
            && (removal || AcceptLicenses)
            && (running.Count == 0 || closeApplications.IsChecked == true);
        var apply = new Button
        {
            Content = removal ? T("Remove packages") : T("Apply changes"),
            IsDefault = true,
            IsEnabled = Ready(),
        };
        var cancel = new Button { Content = T("Cancel"), IsCancel = true };
        acceptance.IsCheckedChanged += (_, _) => apply.IsEnabled = Ready();
        closeApplications.IsCheckedChanged += (_, _) => apply.IsEnabled = Ready();
        apply.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        Content = new Grid
        {
            Margin = new Thickness(24),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 18,
            Children =
            {
                new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = Title,
                            FontSize = 24,
                            FontWeight = FontWeight.SemiBold,
                        },
                        new TextBlock
                        {
                            Text = Files.Text(plan["installation"]),
                            TextWrapping = TextWrapping.Wrap,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            MaxLines = 2,
                        },
                        new TextBlock
                        {
                            Text = removal
                                ? T("Your own files and the maintenance application will remain.")
                                : T(
                                    "Required dependencies are included below. No package changes have been applied yet."
                                ),
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            },
        };
        var grid = (Grid)Content;
        var documents = plan["licenses"]!.AsArray();
        var documentPicker = new ComboBox
        {
            ItemsSource = documents
                .Select(d => F("{0} — {1}", Files.Text(d!["package_name"]), Files.Text(d["name"])))
                .ToArray(),
            SelectedIndex = documents.Count > 0 ? 0 : -1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(documentPicker, T("License document"));
        var licenseText = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Text =
                documents.Count > 0
                    ? Files.Text(documents[0]!["text"])
                    : T("No license acceptance is required to remove packages."),
        };
        AutomationProperties.SetName(licenseText, T("License terms and notices"));
        documentPicker.SelectionChanged += (_, _) =>
        {
            if (documentPicker.SelectedIndex >= 0)
            {
                licenseText.Text = Files.Text(documents[documentPicker.SelectedIndex]!["text"]);
                licenseText.CaretIndex = 0;
            }
        };
        var licensePane = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 12,
        };
        licensePane.Children.Add(documentPicker);
        Grid.SetRow(licenseText, 1);
        licensePane.Children.Add(licenseText);
        var changesScroll = new ScrollViewer { Content = changes, Focusable = true };
        AutomationProperties.SetName(changesScroll, T("Package changes"));
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem
                {
                    Header = new TextBlock { Text = T("Package changes"), FontSize = 14 },
                    Content = changesScroll,
                },
                new TabItem
                {
                    Header = new TextBlock { Text = T("Licenses and notices"), FontSize = 14 },
                    Content = licensePane,
                    IsVisible = !removal,
                },
            },
        };
        AutomationProperties.SetName(tabs, T("Package changes and licenses"));
        AutomationProperties.SetHelpText(
            tabs,
            T("Control+Tab switches review tabs; Escape cancels without applying changes.")
        );
        AddHandler(
            KeyDownEvent,
            (_, args) =>
            {
                if (
                    !removal
                    && args.Key == Key.Tab
                    && args.KeyModifiers
                        is KeyModifiers.Control
                            or (KeyModifiers.Control | KeyModifiers.Shift)
                )
                {
                    tabs.SelectedIndex = tabs.SelectedIndex == 0 ? 1 : 0;
                    ((TabItem)tabs.Items[tabs.SelectedIndex]!).Focus(NavigationMethod.Directional);
                    args.Handled = true;
                }
            },
            RoutingStrategies.Tunnel
        );
        Grid.SetRow(tabs, 1);
        grid.Children.Add(tabs);
        var footer = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = storageReady
                        ? T("Free space checked. Requirements are shown under Package changes.")
                        : T(
                            "Not enough free space. Review the requirements under Package changes."
                        ),
                    TextWrapping = TextWrapping.Wrap,
                },
                acceptance,
                closeApplications,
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
        Opened += (_, _) =>
        {
            cancel.Focus();
            if (testReport is null)
            {
                return;
            }
            // Native acceptance renders the same review window as an interactive
            // operation, records its bound plan, and approves only explicit test consent.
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
                    Capture("review.png");
                    if (running.Count > 0)
                    {
                        Archive.Require(
                            !apply.IsEnabled,
                            "Running application close consent was preselected"
                        );
                        closeApplications.IsChecked = true;
                        Archive.Require(
                            apply.IsEnabled
                                == (storageReady && archivesReady && (removal || accepted)),
                            "Shutdown consent did not enable the reviewed operation"
                        );
                        await Task.Delay(150);
                        Capture("review-close-approved.png");
                        closeApplications.IsChecked = false;
                    }
                    if (!removal)
                    {
                        (FocusManager!.GetFocusedElement() ?? this).RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = KeyDownEvent,
                                Key = Key.Tab,
                                KeyModifiers = KeyModifiers.Control,
                            }
                        );
                        Archive.Require(
                            tabs.SelectedIndex == 1,
                            "Keyboard could not open the license tab"
                        );
                        await System.Threading.Tasks.Task.Delay(150);
                        Capture("review-licenses.png");
                    }
                    Width = MinWidth;
                    Height = MinHeight;
                    await Task.Delay(150);
                    UpdateLayout();
                    // A forced layout can invalidate cached composition nodes.
                    // Let that frame render before taking the off-screen bitmap.
                    await Task.Delay(150);
                    Capture("review-compact.png");
                    Archive.Require(
                        removal || licenseText.Bounds.Height >= 60,
                        "License text has no readable viewport at the minimum window size"
                    );
                    var footerOrigin = footer.TranslatePoint(new Point(0, 0), this);
                    Archive.Require(
                        footerOrigin is Point point
                            && point.Y >= 0
                            && point.Y + footer.Bounds.Height <= Bounds.Height,
                        "Review actions are outside the minimum window"
                    );
                    Storage.Write(
                        Path.ChangeExtension(testReport, "review.json"),
                        Archive.Canonical(plan)
                    );
                    Storage.Write(
                        Path.ChangeExtension(testReport, "review-ui.json"),
                        Archive.Canonical(
                            new JsonObject
                            {
                                ["keyboard_accessibility"] = UiAccessibility.Audit(
                                    this,
                                    new Control[]
                                    {
                                        documentPicker,
                                        licenseText,
                                        acceptance,
                                        closeApplications,
                                        cancel,
                                        apply,
                                    }
                                ),
                                ["license_tab_keyboard"] = removal || tabs.SelectedIndex == 1,
                                ["license_count"] = documents.Count,
                                ["storage_sufficient"] = storageReady,
                                ["archives_ready"] = archivesReady,
                                ["apply_enabled"] = apply.IsEnabled,
                                ["running_applications"] = running.Count,
                                ["close_approval_default_off"] =
                                    closeApplications.IsChecked != true,
                                ["license_text_loaded"] =
                                    documents.Count == 0
                                    || licenseText.Text == Files.Text(documents[0]!["text"]),
                            }
                        )
                    );
                    if (!removal)
                    {
                        (FocusManager!.GetFocusedElement() ?? this).RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = KeyDownEvent,
                                Key = Key.Tab,
                                KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
                            }
                        );
                        Archive.Require(
                            tabs.SelectedIndex == 0,
                            "Keyboard could not return to package changes"
                        );
                        await Task.Delay(150);
                    }
                    UiAccessibility.Audit(
                        this,
                        new Control[]
                        {
                            changesScroll,
                            acceptance,
                            closeApplications,
                            cancel,
                            apply,
                        }
                    );
                    Close(accepted && Ready());
                },
                TimeSpan.FromMilliseconds(250)
            );
        };
    }
}
