// Opens a model in a fresh Revit 2026 and waits until the add-in can read it, or ends Revit, for testing the
// add-in without a person at the keyboard.
//
// Give a workshared model's local copy, not its central: Revit opened from the command line opens a central
// itself, without making a local copy.
//
//   RevitSession open <model.rvt> [port]   start Revit on the model, answer the dialogs listed below, and wait
//                                          until the bridge on port (default 48884) reports the document
//   RevitSession wait <model.rvt> [port]   the same for a Revit already started on it
//   RevitSession close                     end every Revit 2026, without saving: only for test models
//
// Dialogs are answered by pressing the named button through UI Automation, never with the mouse. Only these:
//   the add-in security prompt for DF Revit Bridge        Always Load
//   "...you will create a local copy" (opening a central)  OK
//   "...a new local copy with the same name..."            Overwrite existing copy
//   Opening Worksets                                       OK (opens the worksets as last specified)
//   any notice with only Close (and Show details)          Close (nothing to choose)
// Any other Win32 dialog stops the wait with its text and buttons, and is left for a person.
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

const string RevitExe = @"C:\Program Files\Autodesk\Revit 2026\Revit.exe";

return args.FirstOrDefault() switch
{
    "open" when args.Length >= 2 => await Open(args[1], args.Length > 2 ? int.Parse(args[2]) : 48884),
    "wait" when args.Length >= 2 => await Wait(args[1], args.Length > 2 ? int.Parse(args[2]) : 48884),
    "close" => Close(),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("RevitSession open <model.rvt> [port] | RevitSession wait <model.rvt> [port] | RevitSession close");
    return 2;
}

static Process[] Revits() =>
    Process.GetProcessesByName("Revit").Where(p =>
    {
        try { return string.Equals(p.MainModule?.FileName, RevitExe, StringComparison.OrdinalIgnoreCase); }
        catch { return true; } // cannot inspect it: count it, so nothing is started beside it
    }).ToArray();

static int Close()
{
    var running = Revits();
    foreach (var p in running)
    {
        p.Kill();
        p.WaitForExit(60_000);
    }
    Console.WriteLine(running.Length == 0 ? "No Revit 2026 was running." : $"Ended {running.Length} Revit 2026 without saving.");
    return 0;
}

static async Task<int> Open(string model, int port)
{
    if (!File.Exists(model)) { Console.Error.WriteLine($"No file {model}."); return 1; }
    if (Revits().Length > 0) { Console.Error.WriteLine("Revit 2026 is already running. Close it first (RevitSession close ends it without saving)."); return 1; }

    var revit = Process.Start(new ProcessStartInfo(RevitExe, $"\"{model}\"") { UseShellExecute = true })!;
    Console.WriteLine($"Started Revit 2026 (process {revit.Id}) on {Path.GetFileName(model)}. Large models take minutes.");
    return await WaitFor(revit, model, port);
}

static async Task<int> Wait(string model, int port)
{
    var running = Revits();
    if (running.Length != 1) { Console.Error.WriteLine($"{running.Length} Revit 2026 running; this waits for exactly one."); return 1; }
    return await WaitFor(running[0], model, port);
}

static async Task<int> WaitFor(Process revit, string model, int port)
{
    var stem = Path.GetFileNameWithoutExtension(model);
    var started = Stopwatch.StartNew();
    var limit = TimeSpan.FromMinutes(30);
    var lastNote = "";

    while (started.Elapsed < limit)
    {
        await Task.Delay(2000);
        if (revit.HasExited) { Console.Error.WriteLine("Revit exited."); return 1; }

        var stop = AnswerDialogs(revit.Id);
        if (stop is not null) { Console.Error.WriteLine(stop); return 1; }

        var title = await DocumentTitle(port);
        if (title is not null && title.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"Open after {started.Elapsed.TotalMinutes:0.0} min: {title}");
            return 0;
        }
        var note = title is null ? "waiting for the add-in" : $"the add-in reports '{title}'";
        if (note != lastNote) { Console.WriteLine($"{started.Elapsed.TotalSeconds:0}s: {note}"); lastNote = note; }
    }
    Console.Error.WriteLine($"Still not open after {limit.TotalMinutes:0} minutes.");
    return 1;
}

// Presses the expected button in a known dialog; returns why to stop for any other dialog, or null.
static string? AnswerDialogs(int pid)
{
    // Dialogs are top-level windows of Revit's or windows held under its main window.
    List<AutomationElement> windows;
    try
    {
        var main = Process.GetProcessById(pid).MainWindowHandle.ToInt32();
        var top = AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, pid))
            .Cast<AutomationElement>().ToList();
        windows = top.Where(w => w.Current.NativeWindowHandle != main)
            .Concat(top.SelectMany(w => w.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)).Cast<AutomationElement>()))
            .ToList();
    }
    catch (Exception) { return null; } // Revit is busy; look again next time

    foreach (var w in windows)
    {
        List<AutomationElement> buttons;
        string text;
        try
        {
            buttons = w.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Where(b => b.Current.IsEnabled && !string.IsNullOrWhiteSpace(b.Current.Name)).ToList();
            text = w.Current.Name + " " + string.Join(" ", w.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                .Where(e => e.Current.ControlType == ControlType.Text || e.Current.ControlType == ControlType.Document)
                .Select(e => e.Current.Name).Where(n => !string.IsNullOrWhiteSpace(n)));
        }
        catch (Exception) { continue; }
        if (string.IsNullOrWhiteSpace(text) || buttons.Count == 0) continue; // still being drawn

        var want =
            text.Contains("publisher of this add-in could not be verified", StringComparison.OrdinalIgnoreCase)
                ? (text.Contains("DF Revit Bridge", StringComparison.OrdinalIgnoreCase) ? "Always Load" : null)
            : text.Contains("you will create a local copy", StringComparison.OrdinalIgnoreCase) ? "OK"
            : text.Contains("same name as one that already exists", StringComparison.OrdinalIgnoreCase) ? "Overwrite existing copy"
            : text.StartsWith("Opening Worksets", StringComparison.OrdinalIgnoreCase) ? "OK"
            : w.Current.ClassName == "#32770" && buttons.All(b => b.Current.Name is "Close" or "Show details" or "Hide details") ? "Close"
            : null;
        var names = string.Join(" | ", buttons.Select(b => b.Current.Name));
        var button = want is null ? null : buttons.FirstOrDefault(b => b.Current.Name.StartsWith(want, StringComparison.OrdinalIgnoreCase));
        if (button is null && want is null && w.Current.ClassName != "#32770") continue; // a tool window, not a dialog
        if (button is null)
            return $"Stopped at a dialog this does not answer, left for you: \"{text.Trim()}\" Buttons: {names}";
        if (!button.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            return $"The '{want}' button cannot be pressed through UI Automation: \"{text.Trim()}\"";
        Console.WriteLine($"Answered \"{Short(text)}\" with {button.Current.Name}.");
        try { ((InvokePattern)invoke).Invoke(); } catch (TimeoutException) { } // Revit goes on working before it answers
        return null;
    }
    return null;
}

static string Short(string s) => s.Length <= 90 ? s.Trim() : s[..90].Trim() + "…";

// The open document's title as the add-in reports it, or null until it answers with one.
static async Task<string?> DocumentTitle(int port)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    var body = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"revit_status","arguments":{}}}""";
    try
    {
        var response = await http.PostAsync($"http://localhost:{port}/mcp", new StringContent(body, Encoding.UTF8, "application/json"));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var text = json.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        using var status = JsonDocument.Parse(text);
        return status.RootElement.TryGetProperty("document", out var doc) && doc.ValueKind == JsonValueKind.Object
            ? doc.GetProperty("title").GetString()
            : null;
    }
    catch (Exception)
    {
        return null; // not listening yet, or Revit busy
    }
}
