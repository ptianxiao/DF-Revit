using System.IO;
using Autodesk.Revit.UI;
using DFRevit.Bridge;

namespace DFRevit.Addin;

public sealed class App : IExternalApplication
{
    // The app's dev and preview servers and its Firebase Hosting site. DFREVIT_ORIGINS adds more, comma separated.
    private static readonly string[] AppOrigins =
    [
        "http://localhost:5273",
        "http://localhost:5274",
        "https://panel-upgrading.web.app",
        "https://panel-upgrading.firebaseapp.com",
    ];
    private const int MaxIdsInEvent = 2000;

    private BridgeServer? _server;

    public Result OnStartup(UIControlledApplication app)
    {
        // Never fail Revit's startup, whatever happens here: the user has a model to open.
        try
        {
            var port = int.TryParse(Environment.GetEnvironmentVariable("DFREVIT_PORT"), out var p) ? p : BridgeServer.DefaultPort;
            var extra = (Environment.GetEnvironmentVariable("DFREVIT_ORIGINS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var allowWrites = Environment.GetEnvironmentVariable("DFREVIT_ALLOW_WRITES") == "1";

            var tools = new ToolRegistry();
            var hub = new BridgeHub(tools);
            RevitTools.Register(tools, hub, new RevitDispatcher(app), allowWrites);

            var instructions = "Works on the Autodesk Revit model open on this computer. Start with revit_status. " +
                (allowWrites ? "set_parameter changes the model; confirm with the user first. " : "The model is read-only here. ") +
                "To show geometry in the three.js app use send_geometry_to_app, which sends it straight to the app and returns only a summary.";
            _server = new BridgeServer(tools, hub, port, AppOrigins.Concat(extra), instructions);
            _server.Start();
            PushEvents(app, hub);
            Log.Write($"Listening on http://localhost:{port}/ (writes {(allowWrites ? "on" : "off")})");
        }
        catch (Exception e)
        {
            Log.Write($"Failed to start: {e}");
        }
        return Result.Succeeded;
    }

    public Result OnShutdown(UIControlledApplication app)
    {
        _server?.Dispose();
        return Result.Succeeded;
    }

    private static void PushEvents(UIControlledApplication app, BridgeHub hub)
    {
        app.SelectionChanged += (_, e) =>
        {
            if (hub.ClientCount == 0) return;
            var ids = e.GetSelectedElements();
            hub.Broadcast("selectionChanged", new
            {
                document = e.GetDocument().Title,
                count = ids.Count,
                ids = ids.Take(MaxIdsInEvent).Select(i => i.Value).ToList(),
            });
        };
        app.ViewActivated += (_, e) =>
        {
            if (hub.ClientCount > 0) hub.Broadcast("viewActivated", new { document = e.Document.Title, view = e.CurrentActiveView.Name, viewId = e.CurrentActiveView.Id.Value });
        };
        app.ControlledApplication.DocumentChanged += (_, e) =>
        {
            if (hub.ClientCount == 0) return;
            var added = e.GetAddedElementIds();
            var modified = e.GetModifiedElementIds();
            var deleted = e.GetDeletedElementIds();
            hub.Broadcast("documentChanged", new
            {
                document = e.GetDocument().Title,
                added = added.Take(MaxIdsInEvent).Select(i => i.Value).ToList(),
                modified = modified.Take(MaxIdsInEvent).Select(i => i.Value).ToList(),
                deleted = deleted.Take(MaxIdsInEvent).Select(i => i.Value).ToList(),
                truncated = added.Count > MaxIdsInEvent || modified.Count > MaxIdsInEvent || deleted.Count > MaxIdsInEvent,
            });
        };
    }
}

internal static class Log
{
    private static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DFRevit", "bridge.log");

    public static void Write(string line)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {line}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // A log that cannot be written must not take Revit down.
        }
    }
}
