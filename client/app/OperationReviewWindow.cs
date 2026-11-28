using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wpilib.Installer;

internal sealed class OperationReviewWindow : Window
{
    readonly CheckBox acceptance;
    public bool AcceptLicenses => acceptance.IsChecked == true;

    public OperationReviewWindow(JsonObject plan, bool accepted, string? testReport)
    {
        var operation = Files.Text(plan["operation"]);
        bool removal = operation is "remove" or "uninstall";
        Title = removal ? "Review package removal" : "Review package changes";
        Width = 740;
        Height = 620;
        MinWidth = 600;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var changes = new StackPanel { Spacing = 10 };
        AutomationProperties.SetName(changes, "Package changes including required dependencies");
        foreach (var row in plan["changes"]!.AsArray())
        {
            var action = Files.Text(row!["action"]);
            var label = action switch
            {
                "install" => "Install",
                "update" => "Update",
                "remove" => "Remove",
                _ => "Keep",
            };
            var version =
                action == "update"
                    ? $"{Files.Text(row["installed"])} → {Files.Text(row["available"])}"
                    : Files.Text(row["available"] ?? row["installed"]);
            changes.Children.Add(
                new TextBlock
                {
                    Text = $"{label}: {Files.Text(row["name"])} ({version})",
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        }
        var payload = plan["selected_payload_bytes"]!.GetValue<long>();
        var size = plan["payload_sizes_complete"]!.GetValue<bool>()
            ? $"Selected package contents: {payload / (1024.0 * 1024):N1} MiB. Temporary working space is additional."
            : "The catalog does not include complete package sizes.";
        acceptance = new CheckBox
        {
            Content = "I have reviewed and accept the selected packages’ licenses.",
            IsChecked = accepted,
            IsVisible = !removal,
        };
        var apply = new Button
        {
            Content = removal ? "Remove packages" : "Apply changes",
            IsDefault = true,
            IsEnabled = removal || accepted,
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        acceptance.IsCheckedChanged += (_, _) => apply.IsEnabled = removal || AcceptLicenses;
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
                        },
                        new TextBlock
                        {
                            Text = removal
                                ? "Your own files and the maintenance application will remain."
                                : "Required dependencies are included below. No package changes have been applied yet.",
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            },
        };
        var grid = (Grid)Content;
        var scroll = new ScrollViewer { Content = changes };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        var footer = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = size, TextWrapping = TextWrapping.Wrap },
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
                () =>
                {
                    var png = Path.ChangeExtension(testReport, "review.png");
                    using var bitmap = new RenderTargetBitmap(
                        new PixelSize((int)Bounds.Width, (int)Bounds.Height),
                        new Vector(96, 96)
                    );
                    bitmap.Render(this);
                    bitmap.Save(png, PngBitmapEncoderOptions.Default);
                    Storage.Write(
                        Path.ChangeExtension(testReport, "review.json"),
                        Archive.Canonical(plan)
                    );
                    Close(accepted);
                },
                TimeSpan.FromMilliseconds(250)
            );
        };
    }
}
