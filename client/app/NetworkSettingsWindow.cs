using System.Net;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Wpilib.Installer;

internal sealed class NetworkSettingsWindow : Window
{
    public NetworkSettingsWindow(string? testReport)
    {
        Title = "Network settings";
        Width = 740;
        Height = 680;
        MinWidth = 600;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var mode = new ComboBox
        {
            ItemsSource = new[]
            {
                "System proxy settings",
                "Direct connection (no proxy)",
                "Manual proxy",
            },
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var proxy = new TextBox { PlaceholderText = "http://proxy.example.org:8080" };
        var username = new TextBox();
        var password = new TextBox { PasswordChar = '●' };
        var caFile = new TextBox { PlaceholderText = "Optional public root CA certificate file" };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 4 };
        var browse = new Button { Content = "Browse…" };
        var save = new Button { Content = "Save settings" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var defaults = new Button { Content = "Use system defaults" };
        bool saving = false;
        void Name(Control control, string name) => AutomationProperties.SetName(control, name);
        Name(mode, "Proxy mode");
        Name(proxy, "Proxy server URL");
        Name(username, "Proxy username for this session");
        Name(password, "Proxy password for this session");
        Name(caFile, "Additional TLS root CA PEM file");
        UiAccessibility.Text(error, "Network settings status", announce: true);
        try
        {
            var options = NetworkTransport.EditableOptions;
            mode.SelectedIndex = options.ProxyMode switch
            {
                "direct" => 1,
                "manual" => 2,
                _ => 0,
            };
            proxy.Text = options.ProxyUrl;
            caFile.Text = options.ExtraCaFile;
            var credentials = NetworkTransport.EditableCredentials;
            username.Text = credentials?.UserName;
            password.Text = credentials?.Password;
        }
        catch (Exception exception)
        {
            mode.SelectedIndex = 0;
            error.Text =
                "Saved settings could not be loaded. Correct the settings and save to replace them. "
                + exception.Message;
        }
        void UpdateMode()
        {
            proxy.IsEnabled = username.IsEnabled = password.IsEnabled = mode.SelectedIndex == 2;
        }
        mode.SelectionChanged += (_, _) => UpdateMode();
        UpdateMode();
        defaults.Click += (_, _) =>
        {
            mode.SelectedIndex = 0;
            proxy.Text = username.Text = password.Text = caFile.Text = "";
            error.Text = "System defaults selected. Save to apply them.";
        };
        browse.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Choose public root CA certificates",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("PEM certificates")
                        {
                            Patterns = ["*.pem", "*.crt", "*.cer"],
                        },
                    ],
                }
            );
            if (picked.Count > 0)
            {
                caFile.Text = picked[0].TryGetLocalPath();
                if (caFile.Text is null)
                {
                    error.Text = "Choose a local PEM certificate file.";
                }
            }
        };
        save.Click += async (_, _) =>
        {
            saving = true;
            save.IsEnabled = cancel.IsEnabled = defaults.IsEnabled = false;
            error.Text = "Checking and saving network settings…";
            try
            {
                var options = new NetworkOptions
                {
                    ProxyMode = mode.SelectedIndex switch
                    {
                        1 => "direct",
                        2 => "manual",
                        _ => "system",
                    },
                    ProxyUrl = mode.SelectedIndex == 2 ? proxy.Text?.Trim() : null,
                    ExtraCaFile = string.IsNullOrWhiteSpace(caFile.Text)
                        ? null
                        : caFile.Text.Trim(),
                };
                Archive.Require(
                    mode.SelectedIndex != 2
                        || string.IsNullOrEmpty(password.Text)
                        || !string.IsNullOrWhiteSpace(username.Text),
                    "Enter a proxy username or clear the password"
                );
                var credentials =
                    mode.SelectedIndex == 2 && !string.IsNullOrWhiteSpace(username.Text)
                        ? new NetworkCredential(username.Text, password.Text ?? "")
                        : null;
                await Task.Run(() => NetworkTransport.Configure(options, credentials, save: true));
                saving = false;
                Close(true);
            }
            catch (Exception exception)
            {
                error.Text = "Could not save settings. " + exception.Message;
            }
            finally
            {
                saving = false;
                save.IsEnabled = cancel.IsEnabled = defaults.IsEnabled = true;
            }
        };
        cancel.Click += (_, _) => Close(false);
        Closing += (_, args) => args.Cancel = saving;
        var body = new StackPanel { Spacing = 10 };
        void Text(string text) =>
            body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        Text(
            "These settings apply to package checks and downloads. System mode uses configured proxies and trusted certificates."
        );
        Text("Proxy connection");
        body.Children.Add(mode);
        Text("Proxy server URL");
        body.Children.Add(proxy);
        Text("Proxy username (this session only)");
        body.Children.Add(username);
        Text("Proxy password (this session only)");
        body.Children.Add(password);
        Text(
            "Proxy credentials stay in memory and are not saved. System mode can also use credentials provided by your environment's proxy settings."
        );
        Text("Additional root CA certificates (PEM, optional)");
        var caRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
        };
        caRow.Children.Add(caFile);
        Grid.SetColumn(browse, 1);
        caRow.Children.Add(browse);
        body.Children.Add(caRow);
        Text(
            "The app can also trust certificates issued by these roots. Hostname, expiry and server-authentication checks remain enabled. This does not change the operating system's trust store."
        );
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
            }
        );
        var scroll = new ScrollViewer { Content = body };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        var footer = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                error,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 12,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { defaults, cancel, save },
                },
            },
        };
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        Content = grid;
        Opened += (_, _) =>
        {
            mode.Focus();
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
                    Capture("network-settings.png");
                    Width = MinWidth;
                    Height = MinHeight;
                    await Task.Delay(150);
                    UpdateLayout();
                    Capture("network-settings-compact.png");
                    var point = footer.TranslatePoint(new Point(0, 0), this);
                    Storage.Write(
                        Path.ChangeExtension(testReport, "network-settings-ui.json"),
                        Archive.Canonical(
                            new JsonObject
                            {
                                ["manual_proxy_fields_enabled"] =
                                    proxy.IsEnabled && username.IsEnabled && password.IsEnabled,
                                ["password_masked"] = password.PasswordChar != '\0',
                                ["footer_visible"] =
                                    point is Point origin
                                    && origin.Y >= 0
                                    && origin.Y + footer.Bounds.Height <= Bounds.Height,
                                ["configuration_saved"] = false,
                                ["keyboard_accessibility"] = UiAccessibility.Audit(
                                    this,
                                    new Control[]
                                    {
                                        mode,
                                        proxy,
                                        username,
                                        password,
                                        caFile,
                                        browse,
                                        defaults,
                                        cancel,
                                        save,
                                    }
                                ),
                            }
                        )
                    );
                    // UI inspection never writes settings or stores proxy credentials.
                    Close(false);
                },
                TimeSpan.FromMilliseconds(250)
            );
        };
    }
}
