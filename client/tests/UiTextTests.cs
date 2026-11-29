using System.Globalization;
using Wpilib.Installer;
using Wpilib.Installer.Ui;

internal static class UiTextTests
{
    public static void Run()
    {
        UiText.Initialize();
        if (
            UiText.T("Cancel") != "Cancel"
            || UiText.T("A future source message") != "A future source message"
        )
        {
            throw new Exception("English UI fallback changed");
        }
        const string format =
            "Selected package contents: {0:N1} MiB. Temporary working space is additional.";
        var expected = string.Format(CultureInfo.InvariantCulture, format, 1234.5);
        if (UiText.F(format, 1234.5) != expected)
        {
            throw new Exception("UI numeric formatting changed");
        }
        var parsed = Request.Parse(["--ui-language", "en", "--command", "list"]);
        if (parsed.UiLanguage != "en" || parsed.Command != "list")
        {
            throw new Exception("UI language changed command parsing");
        }
        foreach (
            var language in new[] { "qps-ploc", "../en", "en/not-a-language", "zz-not-shipped" }
        )
        {
            try
            {
                UiText.Initialize(language);
                throw new Exception("Unsupported or test-only UI language was accepted");
            }
            catch (IOException) { }
        }
        foreach (
            var args in new[]
            {
                new[] { "--ui-test-contrast", "dark" },
                new[] { "--ui-test-contrast", "unknown", "--ui-test-report", "fixture.json" },
            }
        )
        {
            try
            {
                Request.Parse(args);
                throw new Exception("Contrast test override escaped report-only validation");
            }
            catch (IOException) { }
        }
        var contrast = Request.Parse([
            "--ui-test-contrast",
            "light",
            "--ui-test-report",
            "fixture.json",
        ]);
        if (contrast.UiTestContrast != "light")
            throw new Exception("Contrast test palette was not retained");
        UiText.ValidateTranslation("{0} / {1}", "{1} / {0}");
        UiText.ValidateTranslation("{{{0}}}", "{{{0}}}");
        try
        {
            UiText.ValidateTranslation("{0} / {1}", "{1}");
            throw new Exception("Translation silently omitted a required argument");
        }
        catch (IOException) { }
        UiText.Initialize("qps-ploc", testing: true);
        var expanded = UiText.F(format, 1234.5);
        if (
            !expanded.StartsWith("[ ")
            || expanded.Length <= expected.Length
            || !expanded.Contains("1,234.5")
        )
        {
            throw new Exception("Expanded UI language changed arguments or did not expand text");
        }
        UiText.Initialize();
        Console.WriteLine(
            "Passed embedded UI catalog, fallback, placeholder formatting and test-language isolation"
        );
    }
}
