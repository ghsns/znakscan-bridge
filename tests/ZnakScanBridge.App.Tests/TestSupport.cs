using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using Xunit;
using ZnakScanBridge.Core;

// WinForms and clipboard are process-wide; running them in parallel is flaky.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ZnakScanBridge.App.Tests;

internal static class Sta
{
    public static void Run(Action action, int timeoutMs = 60000)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "ZnakScanBridge.StaTest",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(timeoutMs))
            throw new TimeoutException($"STA test did not finish in {timeoutMs} ms.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

internal sealed class TestEnvironment : IDisposable
{
    private readonly string _root;

    public TestEnvironment(bool withForm = true)
    {
        _root = Path.Combine(Path.GetTempPath(), "znakscan-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var inDir = Path.Combine(_root, "In");
        var outDir = Path.Combine(_root, "Out");
        var processedDir = Path.Combine(_root, "Processed");
        Directory.CreateDirectory(inDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(processedDir);

        var cli = CliOptions.Parse(new[]
        {
            "--config", Path.Combine(_root, "config.json"),
            "--in", inDir,
            "--out", outDir,
            "--processed", processedDir,
        });
        // Keep tests away from the real Bridge folder (1c_scan_settings.txt next to
        // the exe); the auto-write itself is covered by OneCSettingsAutoWriteTests.
        File.WriteAllText(Path.Combine(_root, "config.json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 2,
                inDir,
                outDir,
                processedDir,
                oneCScanSettingsEnabled = false,
            }));

        App = new AppBootstrap(cli);
        if (withForm)
            Form = new MainForm(App);
    }

    public string Root => _root;
    public string InDir => Path.Combine(_root, "In");
    public AppBootstrap App { get; }
    public MainForm? Form { get; }

    public void Dispose()
    {
        try { Form?.Dispose(); } catch { /* test cleanup */ }
        try { App.Dispose(); } catch { /* test cleanup */ }
        try { Directory.Delete(_root, recursive: true); } catch { /* test cleanup */ }
    }
}

internal static class UiTree
{
    public static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    public static string[] Texts(Control root) =>
        Descendants(root).Select(c => c.Text ?? "").ToArray();

    public static Button? Button(Control root, string text) =>
        Descendants(root).OfType<Button>().FirstOrDefault(b => b.Text == text);
}
