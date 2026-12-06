using System.Windows.Automation;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using DFRevit.Bridge;

namespace DFRevit.Addin;

/// <summary>
/// Makes a design option the one being edited. The Revit API can read the active option but not set it, so this
/// picks it in the Design Options box on Revit's status bar through UI Automation: the control is found by its
/// place and contents, and its item selected directly, never by screen position, the mouse or a click. The
/// result is read back through the API; only a switch the API confirms counts.
/// </summary>
internal static class DesignOptionSwitch
{
    // In a large model a switch keeps Revit busy for most of a minute, as it does when picked by hand. The API is
    // asked until it has settled, for up to this long.
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan IdleGiveUp = TimeSpan.FromSeconds(20);

    /// <summary>An option as the API lists it, or the main model (Id null).</summary>
    internal sealed record Target(long? Id, string? Set, string Name, bool IsPrimary);

    private sealed record Snapshot(IntPtr MainWindow, long? ActiveId, List<Target> Options);

    public static async Task<object?> Run(RevitDispatcher revit, long? optionId, string? option, string? set, bool mainModel, CancellationToken ct)
    {
        // The current list, so options added or renamed since are found.
        var snap = await revit.Run(app =>
        {
            var doc = app.ActiveUIDocument?.Document ?? throw new ToolException("No document is open in Revit.");
            var options = new FilteredElementCollector(doc).OfClass(typeof(DesignOption)).Cast<DesignOption>()
                .Select(o =>
                {
                    var setId = o.get_Parameter(BuiltInParameter.OPTION_SET_ID)?.AsElementId() ?? ElementId.InvalidElementId;
                    return new Target(o.Id.Value, doc.GetElement(setId)?.Name, o.Name, o.IsPrimary);
                })
                .ToList();
            return new Snapshot(app.MainWindowHandle, ActiveId(doc), options);
        }, ct);

        var resolved = Resolve(snap.Options, optionId, option, set, mainModel);
        if (resolved is not Target target) return resolved; // candidates or not found: nothing is switched

        var before = Describe(snap.Options, snap.ActiveId);
        if (snap.ActiveId == target.Id) return new { status = "unchanged", message = "That option is already the one being edited.", active = before };

        // UI Automation into Revit's own window must not run on Revit's thread, which has to stay free to answer it.
        await Task.Run(() =>
        {
            var items = FindCombo(snap.MainWindow, snap.Options);
            Select(items[FindItem(items, snap.Options, target)]);
        }, ct);
        var after = await WaitForActive(revit, target.Id, ct);

        var active = Describe(snap.Options, after);
        if (after != target.Id)
            throw new ToolException($"Revit did not switch to {Label(target)}. The option being edited is still {Label(active)}.");
        return new { status = "switched", from = before, active };
    }

    private static long? ActiveId(Document doc)
    {
        var id = DesignOption.GetActiveDesignOptionId(doc);
        return id == ElementId.InvalidElementId ? null : id.Value;
    }

    /// <summary>The option being edited once Revit has switched to the one wanted, or has stayed idle without
    /// switching for a while (it answers at once, so it is not busy), or the wait has run out.</summary>
    private static async Task<long?> WaitForActive(RevitDispatcher revit, long? want, CancellationToken ct)
    {
        var until = DateTime.UtcNow + Settle;
        var idleSince = (DateTime?)null;
        while (true)
        {
            var asked = DateTime.UtcNow;
            long? now;
            try
            {
                now = await revit.Run(app => ActiveId(app.ActiveUIDocument!.Document), ct);
            }
            catch (ToolException) when (DateTime.UtcNow < until)
            {
                idleSince = null;
                continue; // Revit is still busy switching: its queue waited out the dispatcher's timeout.
            }
            if (now == want || DateTime.UtcNow > until) return now;
            idleSince = DateTime.UtcNow - asked < TimeSpan.FromSeconds(1) ? idleSince ?? asked : null;
            if (idleSince is { } idle && DateTime.UtcNow - idle > IdleGiveUp) return now;
            await Task.Delay(500, ct);
        }
    }

    private static Target Describe(List<Target> options, long? id) =>
        id is null ? new Target(null, null, "Main Model", false)
        : options.FirstOrDefault(o => o.Id == id) ?? new Target(id, null, $"option {id}", false);

    private static string Label(Target t) => t.Id is null ? "the Main Model" : $"'{t.Name}' in set '{t.Set}' (id {t.Id})";

    private static object Candidate(Target t) => new { id = t.Id, set = t.Set, name = t.Name, isPrimary = t.IsPrimary };

    /// <summary>Exactly one option, or an answer listing the candidates. Never a guess.</summary>
    private static object Resolve(List<Target> options, long? optionId, string? option, string? set, bool mainModel)
    {
        if (mainModel || (optionId is null && option is not null && Same(option, "Main Model") && set is null))
            return new Target(null, null, "Main Model", false);
        if (optionId is long id)
            return options.FirstOrDefault(o => o.Id == id) ?? throw new ToolException($"No design option {id}. design_options lists them.");
        if (string.IsNullOrWhiteSpace(option)) throw new ToolException("Give optionId, option (with set if names repeat), or mainModel: true.");

        var inSet = set is null ? options : options.Where(o => Same(o.Set, set)).ToList();
        if (set is not null && inSet.Count == 0)
            return new { status = "not_found", message = $"No option set named '{set}'.", sets = options.Select(o => o.Set).Distinct().OrderBy(s => s).ToList() };

        var exact = inSet.Where(o => Same(o.Name, option)).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1)
            return new
            {
                status = "ambiguous",
                message = $"{exact.Count} options are named '{option}'. Ask which one, then call again with optionId or set.",
                candidates = exact.Select(Candidate).ToList(),
            };

        // No option by that name. A set by that name, or near names, are offered, not chosen.
        var setNamed = set is null ? options.Where(o => Same(o.Set, option)).ToList() : [];
        var near = inSet.Where(o => Squash(o.Name).Contains(Squash(option)) || Squash(option).Contains(Squash(o.Name))
                                    || (set is null && Squash(o.Set).Contains(Squash(option)))).ToList();
        return new
        {
            status = setNamed.Count > 0 ? "ambiguous" : "not_found",
            message = setNamed.Count > 0
                ? $"'{option}' is an option set, not an option. Ask which of its options, then call again with optionId."
                : $"No option named '{option}'{(set is null ? "" : $" in set '{set}'")}.",
            candidates = (setNamed.Count > 0 ? setNamed : near).Select(Candidate).ToList(),
        };
    }

    /// <summary>A name as compared: case and surrounding space ignored, the inside kept, so "Centerfield (Old)" is
    /// not "Centerfield(Old)"; the primary option's marker, "  &lt;primary&gt;" in Revit, is left off.</summary>
    private static string Norm(string? s)
    {
        var t = (s ?? "").Trim().ToLowerInvariant();
        foreach (var marker in new[] { "<primary>", "(primary)" })
            if (t.EndsWith(marker)) t = t[..^marker.Length].TrimEnd();
        return t;
    }

    /// <summary>Spacing ignored too: only for offering candidates, never for deciding a name matches.</summary>
    private static string Squash(string? s) => string.Concat(Norm(s).Where(c => !char.IsWhiteSpace(c)));

    private static bool Same(string? a, string? b) => a is not null && b is not null && Norm(a) == Norm(b);

    // ---- The control ----

    private static readonly string NotFound =
        "Could not find the Design Options box on Revit's status bar (the control was not found). It may be hidden " +
        "(View > User Interface > Status Bar - Design Options), or this Revit's version or language lays it out differently.";

    /// <summary>The items of the status bar combo box that lists the model's design options.</summary>
    /// <remarks>The status bar is found as a Windows control by its class, and only it is searched with UI
    /// Automation: searching the whole window walks every ribbon control, which takes about ten seconds.</remarks>
    private static List<AutomationElement> FindCombo(IntPtr mainWindow, List<Target> options)
    {
        if (mainWindow == IntPtr.Zero) throw new ToolException(NotFound);
        var scored = StatusBars(mainWindow)
            .SelectMany(b => AutomationElement.FromHandle(b)
                .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox)).Cast<AutomationElement>())
            .Select(c => (combo: c, items: ItemElements(c)))
            .Select(x => (x.combo, x.items, score: x.items.Count(i => options.Any(o => Matches(i.Current.Name ?? "", o)))))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .ToList();
        if (scored.Count == 0) throw new ToolException(NotFound);
        if (scored.Count > 1 && scored[0].score == scored[1].score)
            throw new ToolException("Found more than one status bar box listing design options, so the control is not certain. Nothing was switched.");
        if (!scored[0].combo.Current.IsEnabled)
            throw new ToolException("The Design Options box is greyed out: Revit may be in an edit mode or a command. Finish that and try again.");
        return scored[0].items;
    }

    /// <summary>Every Windows status bar (class msctls_statusbar32) inside the main window.</summary>
    private static List<IntPtr> StatusBars(IntPtr mainWindow)
    {
        var bars = new List<IntPtr>();
        var name = new System.Text.StringBuilder(64);
        EnumChildWindows(mainWindow, (h, _) =>
        {
            name.Clear();
            if (GetClassName(h, name, name.Capacity) > 0 && name.ToString() == "msctls_statusbar32") bars.Add(h);
            return true;
        }, IntPtr.Zero);
        return bars;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int capacity);

    private static List<AutomationElement> ItemElements(AutomationElement combo) =>
        combo.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>().ToList();

    private static bool Matches(string item, Target o) => Same(item, o.Name);

    private static void Select(AutomationElement item)
    {
        if (!item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p))
            throw new ToolException("The Design Options item cannot be selected through UI Automation. Nothing was switched.");
        try
        {
            ((SelectionItemPattern)p).Select();
        }
        catch (TimeoutException)
        {
            // Revit acts on the pick before answering, and a large option takes longer than UI Automation waits.
            // Whether it took is read back through the API.
        }
    }

    /// <summary>
    /// The box lists the main model first, then each option set's name as a heading followed by its options, so an
    /// option name that repeats between sets is told apart by the heading above it. The list is read in that order
    /// and checked against the API's; if it does not fit, nothing is picked.
    /// </summary>
    private static int FindItem(List<AutomationElement> items, List<Target> options, Target target)
    {
        var names = items.Select(i => i.Current.Name ?? "").ToList();
        var sets = options.Select(o => o.Set).Distinct().ToList();
        var seen = new HashSet<string?>();
        string? current = null;
        var main = new List<int>();
        var hits = new List<int>();
        var unplaced = new List<string>();
        for (var i = 0; i < names.Count; i++)
        {
            var text = names[i];
            var inCurrent = current is not null && options.Any(o => o.Set == current && Matches(text, o));
            if (inCurrent)
            {
                if (target.Id is not null && target.Set == current && Matches(text, target)) hits.Add(i);
                continue;
            }
            var heading = sets.FirstOrDefault(s => !seen.Contains(s) && Same(s, text));
            if (heading is not null)
            {
                seen.Add(heading);
                current = heading;
                continue;
            }
            if (current is null) main.Add(i);
            else unplaced.Add(text);
        }

        var list = string.Join(" | ", names);
        if (unplaced.Count > 0 || main.Count != 1)
            throw new ToolException($"The Design Options box does not read as the API's list of options, so no item is picked. Its items: {list}. Nothing was switched.");
        if (target.Id is null) return main[0];
        if (hits.Count == 1) return hits[0];
        throw new ToolException(hits.Count == 0
            ? $"The Design Options box has no item for {Label(target)}. Its items: {list}. Nothing was switched."
            : $"The Design Options box has {hits.Count} items that could be {Label(target)}, so it cannot tell which. Nothing was switched.");
    }
}
