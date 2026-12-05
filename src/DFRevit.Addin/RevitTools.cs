using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using DFRevit.Bridge;

namespace DFRevit.Addin;

/// <summary>The operations on the open model. Every call into the Revit API goes through the dispatcher.</summary>
internal static class RevitTools
{
    private const double MetresPerFoot = 0.3048;
    private const int MaxPage = 1000;
    private const int MaxGeometryPage = 5000;
    private static readonly TimeSpan AppTimeout = TimeSpan.FromSeconds(30);

    public static void Register(ToolRegistry tools, BridgeHub hub, RevitDispatcher revit, bool allowWrites)
    {
        tools.Add(new Tool(
            "revit_status",
            "What is open in Revit: the document, active view, shared coordinate transform, whether writes are enabled, and how many app tabs and Rhinos are connected. Call this first.",
            Schema.Object(),
            async (_, ct) => await revit.Run<object?>(app => Status(app, hub, allowWrites), ct)));

        tools.Add(new Tool(
            "list_categories",
            "The model categories in use, with element counts, largest first.",
            Schema.Object(),
            async (_, ct) => await revit.Run<object?>(app => ListCategories(Doc(app)), ct)));

        tools.Add(new Tool(
            "query_elements",
            "A page of elements in a category, with their id, name, type and level. Filter by name with nameContains.",
            Schema.Object(
                ["category"],
                ("category", Schema.Str("Category name, such as Walls, or a BuiltInCategory, such as OST_Walls")),
                ("nameContains", Schema.Str("Only elements whose name contains this")),
                ("offset", Schema.Int("Elements to skip; default 0")),
                ("limit", Schema.Int($"Page size; default 100, at most {MaxPage}"))),
            async (a, ct) =>
            {
                var category = a.ReqStr("category");
                var nameContains = a.Str("nameContains");
                var offset = Math.Max(0, a.Int("offset", 0));
                var limit = Math.Clamp(a.Int("limit", 100), 1, MaxPage);
                return await revit.Run<object?>(app => QueryElements(Doc(app), category, nameContains, offset, limit), ct);
            }));

        tools.Add(new Tool(
            "get_element",
            "One element in full: every parameter with its value, and its bounding box in metres.",
            Schema.Object(["id"], ("id", Schema.Int("The element id"))),
            async (a, ct) =>
            {
                var id = a.ReqLong("id");
                return await revit.Run<object?>(app => GetElement(Doc(app), id), ct);
            }));

        tools.Add(new Tool(
            "design_options",
            "The design option being edited now (null when it is the main model), and every option set with its options: which is primary and how many elements each holds.",
            Schema.Object(),
            async (_, ct) => await revit.Run<object?>(app => DesignOptions(Doc(app)), ct)));

        tools.Add(new Tool(
            "set_design_option",
            "Makes a design option the one being edited, as the Design Options box on Revit's status bar does, or goes back to the Main Model. " +
            "Call design_options first: option names repeat between sets, so give optionId, or option with set. When a name is ambiguous " +
            "this returns the candidates and switches nothing; ask the user which. Succeeds only when Revit reports the switch. Does not change the model.",
            Schema.Object(
                null,
                ("optionId", Schema.Int("The option's id, from design_options")),
                ("option", Schema.Str("Or the option's name")),
                ("set", Schema.Str("The option set's name, when option names repeat")),
                ("mainModel", Schema.Bool("true to go back to the Main Model"))),
            async (a, ct) => await DesignOptionSwitch.Run(revit, OptLong(a, "optionId"), a.Str("option"), a.Str("set"), a.Bool("mainModel", false), ct)));

        tools.Add(new Tool(
            "activate_view",
            "Opens a view or sheet in Revit and makes it the active view, by id or by name (a sheet also by its number). " +
            "When a name matches several views this returns the candidates and opens nothing. Does not change the model.",
            Schema.Object(null, ("id", Schema.Int("The view's element id")), ("name", Schema.Str("Or its name"))),
            async (a, ct) =>
            {
                var id = OptLong(a, "id");
                var name = a.Str("name");
                if (id is null && string.IsNullOrWhiteSpace(name)) throw new ToolException("Give id or name.");
                return await revit.Run<object?>(app => ActivateView(UiDoc(app), id, name), ct);
            }));

        tools.Add(new Tool(
            "get_selection",
            "The elements selected in Revit now.",
            Schema.Object(),
            async (_, ct) => await revit.Run<object?>(app =>
            {
                var ui = UiDoc(app);
                return ui.Selection.GetElementIds().Select(id => Summary(ui.Document.GetElement(id))).ToList();
            }, ct)));

        tools.Add(new Tool(
            "select_elements",
            "Selects elements in Revit, replacing the selection, and optionally zooms to them. Does not change the model.",
            Schema.Object(["ids"], ("ids", Schema.IntList("Element ids; empty clears the selection")), ("zoom", Schema.Bool("Zoom the active view to them; default false"))),
            async (a, ct) =>
            {
                var ids = a.Longs("ids") ?? throw new ToolException("Missing argument 'ids'.");
                var zoom = a.Bool("zoom", false);
                return await revit.Run<object?>(app => Select(UiDoc(app), ids, zoom), ct);
            }));

        // Too large for a model's context, and the app needs no AI in between.
        tools.Add(new Tool(
            "export_geometry",
            "Element geometry as triangle meshes, one layer per category, in the shape of the app's model exports. Page with offset until nextOffset is null.",
            GeometrySchema(),
            async (a, ct) =>
            {
                var request = GeometryRequest.From(a);
                return await revit.Run<object?>(app => request.Export(Doc(app)), ct);
            },
            AiVisible: false));

        tools.Add(new Tool(
            "send_geometry_to_app",
            "Sends element geometry straight to the connected three.js app, as a 'geometry' event, and returns only a summary. The geometry does not pass through this conversation.",
            GeometrySchema(),
            async (a, ct) =>
            {
                if (hub.AppCount == 0) throw new ToolException("The app is not connected. Open it with the Revit bridge enabled.");
                var request = GeometryRequest.From(a);
                var export = await revit.Run(app => request.Export(Doc(app)), ct);
                hub.Broadcast("geometry", export, appsOnly: true);
                return new
                {
                    sentTo = hub.AppCount,
                    export.NextOffset,
                    layers = export.Layers.Select(l => new { l.Name, l.Objects, triangles = l.Indices.Count / 3 }).ToList(),
                };
            }));

        tools.Add(new Tool(
            "app_call",
            "Runs a method the connected three.js app registered with its bridge client, and returns its answer. Call the method 'methods' to list what it offers.",
            Schema.Object(["method"], ("method", Schema.Str("The method's name")), ("args", Schema.Any("Its arguments"))),
            async (a, ct) =>
            {
                var method = a.ReqStr("method");
                object? args = a.TryGetProperty("args", out var v) ? v : null;
                return await hub.CallAppAsync(method, args, AppTimeout, ct);
            }));

        if (allowWrites)
            tools.Add(new Tool(
                "set_parameter",
                "Changes a parameter on an element, in one undoable transaction. Changes the model: confirm with the user first.",
                Schema.Object(
                    ["id", "parameter", "value"],
                    ("id", Schema.Int("The element id")),
                    ("parameter", Schema.Str("The parameter's name")),
                    ("value", Schema.Str("The new value; numbers may carry units, such as 3000 mm"))),
                async (a, ct) =>
                {
                    var id = a.ReqLong("id");
                    var parameter = a.ReqStr("parameter");
                    var value = a.ReqStr("value");
                    return await revit.Run<object?>(app => SetParameter(Doc(app), id, parameter, value), ct);
                },
                ReadOnly: false));
    }

    private static JsonObject GeometrySchema() => Schema.Object(
        null,
        ("ids", Schema.IntList("These elements")),
        ("category", Schema.Str("Or every element in this category, by name or BuiltInCategory")),
        ("detail", Schema.Str("coarse, medium (default) or fine")),
        ("coordinates", Schema.Str("internal (default, where the project's Rhino models sit) or shared")),
        ("offset", Schema.Int("Elements to skip; default 0")),
        ("limit", Schema.Int($"Elements per page; default 500, at most {MaxGeometryPage}")));

    private sealed record GeometryRequest(long[]? Ids, string? Category, ViewDetailLevel Detail, bool Shared, int Offset, int Limit)
    {
        public static GeometryRequest From(JsonElement a)
        {
            var ids = a.Longs("ids");
            var category = a.Str("category");
            if (ids is null && category is null) throw new ToolException("Give ids or category.");
            var detail = (a.Str("detail") ?? "medium") switch
            {
                "coarse" => ViewDetailLevel.Coarse,
                "medium" => ViewDetailLevel.Medium,
                "fine" => ViewDetailLevel.Fine,
                var other => throw new ToolException($"Unknown detail '{other}'."),
            };
            var shared = (a.Str("coordinates") ?? "internal") switch
            {
                "shared" => true,
                "internal" => false,
                var other => throw new ToolException($"Unknown coordinates '{other}'."),
            };
            return new GeometryRequest(ids, category, detail, shared, Math.Max(0, a.Int("offset", 0)), Math.Clamp(a.Int("limit", 500), 1, MaxGeometryPage));
        }

        public GeometryResult Export(Document doc)
        {
            IEnumerable<Element> all = Ids is not null
                ? Ids.Select(i => doc.GetElement(new ElementId(i))).Where(e => e is not null)
                : Collect(doc, Category!);
            var page = all.Skip(Offset).Take(Limit + 1).ToList();
            var more = page.Count > Limit;
            var layers = GeometryExport.Export(doc, page.Take(Limit), Detail, Shared);
            return new GeometryResult(
                new { prefix = "revit", producer = "df-revit-bridge", group = "revit", groupName = "Revit" },
                doc.Title,
                Shared ? "shared" : "internal",
                layers,
                Offset,
                more ? Offset + Limit : null);
        }
    }

    private sealed record GeometryResult(object Set, string Source, string Coordinates, List<GeometryExport.Layer> Layers, int Offset, int? NextOffset);

    private static UIDocument UiDoc(UIApplication app) =>
        app.ActiveUIDocument ?? throw new ToolException("No document is open in Revit.");

    private static Document Doc(UIApplication app) => UiDoc(app).Document;

    private static Category ResolveCategory(Document doc, string name)
    {
        foreach (Category c in doc.Settings.Categories)
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c;
        if (Enum.TryParse<BuiltInCategory>(name, true, out var builtIn) && Category.GetCategory(doc, builtIn) is { } found) return found;
        throw new ToolException($"No category '{name}'. list_categories shows the ones in use.");
    }

    private static IEnumerable<Element> Collect(Document doc, string category) =>
        new FilteredElementCollector(doc).OfCategoryId(ResolveCategory(doc, category).Id).WhereElementIsNotElementType();

    private static object Summary(Element e)
    {
        var type = e.Document.GetElement(e.GetTypeId());
        var level = e.LevelId != ElementId.InvalidElementId ? e.Document.GetElement(e.LevelId)?.Name : null;
        return new { id = e.Id.Value, uniqueId = e.UniqueId, name = e.Name, category = e.Category?.Name, type = type?.Name, level };
    }

    private static object Status(UIApplication app, BridgeHub hub, bool allowWrites)
    {
        var ui = app.ActiveUIDocument;
        var revit = app.Application.VersionName;
        var build = app.Application.VersionBuild;
        var rhinoClients = hub.ClientCount - hub.AppCount;
        if (ui is null) return new { revit, build, writesEnabled = allowWrites, appClients = hub.AppCount, rhinoClients, document = (object?)null };

        var doc = ui.Document;
        var t = GeometryExport.SharedTransform(doc);
        var survey = BasePoint.GetSurveyPoint(doc);
        var projectBase = BasePoint.GetProjectBasePoint(doc);
        return new
        {
            revit,
            build,
            writesEnabled = allowWrites,
            appClients = hub.AppCount,
            rhinoClients,
            document = new { title = doc.Title, path = doc.PathName, workshared = doc.IsWorkshared, modified = doc.IsModified, activeView = ui.ActiveView?.Name, site = doc.ActiveProjectLocation.Name, activeDesignOption = ActiveOption(doc) },
            coordinates = new
            {
                sharedOriginMetres = Metres(t.Origin),
                sharedAngleDegrees = Math.Round(Math.Atan2(t.BasisX.Y, t.BasisX.X) * 180 / Math.PI, 4),
                surveyPoint = new { internalMetres = Metres(survey.Position), sharedMetres = Metres(survey.SharedPosition), transformedMetres = Metres(t.OfPoint(survey.Position)) },
                projectBasePoint = new { internalMetres = Metres(projectBase.Position), sharedMetres = Metres(projectBase.SharedPosition), transformedMetres = Metres(t.OfPoint(projectBase.Position)) },
            },
        };
    }

    private static double[] Metres(XYZ p) => [Math.Round(p.X * MetresPerFoot, 3), Math.Round(p.Y * MetresPerFoot, 3), Math.Round(p.Z * MetresPerFoot, 3)];

    private static object ListCategories(Document doc) =>
        new FilteredElementCollector(doc)
            .WhereElementIsNotElementType()
            .Where(e => e.Category is { CategoryType: CategoryType.Model })
            .GroupBy(e => e.Category.Name)
            .Select(g => new { name = g.Key, count = g.Count() })
            .OrderByDescending(c => c.count)
            .ToList();

    private static object QueryElements(Document doc, string category, string? nameContains, int offset, int limit)
    {
        var all = Collect(doc, category);
        if (!string.IsNullOrEmpty(nameContains)) all = all.Where(e => e.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase));
        var list = all.ToList();
        return new
        {
            total = list.Count,
            nextOffset = offset + limit < list.Count ? offset + limit : (int?)null,
            elements = list.Skip(offset).Take(limit).Select(Summary).ToList(),
        };
    }

    private static ElementId OptionSetId(DesignOption o) =>
        o.get_Parameter(BuiltInParameter.OPTION_SET_ID)?.AsElementId() ?? ElementId.InvalidElementId;

    /// <summary>The design option being edited, with its set; null when the main model is active.</summary>
    private static object? ActiveOption(Document doc)
    {
        if (doc.GetElement(DesignOption.GetActiveDesignOptionId(doc)) is not DesignOption o) return null;
        var set = OptionSetId(o);
        return new { id = o.Id.Value, name = o.Name, set = doc.GetElement(set)?.Name, setId = set.Value, isPrimary = o.IsPrimary };
    }

    private static object DesignOptions(Document doc)
    {
        var activeId = DesignOption.GetActiveDesignOptionId(doc);
        var sets = new FilteredElementCollector(doc)
            .OfClass(typeof(DesignOption))
            .Cast<DesignOption>()
            .GroupBy(OptionSetId)
            .Select(g => new
            {
                id = g.Key.Value,
                name = doc.GetElement(g.Key)?.Name,
                options = g.OrderByDescending(o => o.IsPrimary).ThenBy(o => o.Name).Select(o => new
                {
                    id = o.Id.Value,
                    name = o.Name,
                    isPrimary = o.IsPrimary,
                    isActive = o.Id == activeId,
                    elements = new FilteredElementCollector(doc).WherePasses(new ElementDesignOptionFilter(o.Id)).GetElementCount(),
                }).ToList(),
            })
            .OrderBy(s => s.name)
            .ToList();
        return new { active = ActiveOption(doc), editingMainModel = activeId == ElementId.InvalidElementId, sets };
    }

    private static object GetElement(Document doc, long id)
    {
        var e = doc.GetElement(new ElementId(id)) ?? throw new ToolException($"No element {id}.");
        var box = e.get_BoundingBox(null);
        return new
        {
            summary = Summary(e),
            boundingBoxMetres = box is null ? null : new { min = Metres(box.Min), max = Metres(box.Max) },
            parameters = e.Parameters.Cast<Parameter>()
                .Where(p => p.HasValue)
                .Select(p => new
                {
                    name = p.Definition?.Name,
                    value = p.StorageType == StorageType.String ? p.AsString() : p.AsValueString(),
                    readOnly = p.IsReadOnly,
                })
                .OrderBy(p => p.name)
                .ToList(),
        };
    }

    private static long? OptLong(JsonElement a, string name) =>
        a.Str(name) is not { } s ? null
        : long.TryParse(s, out var v) ? v
        : throw new ToolException($"Argument '{name}' must be an integer.");

    private static object ViewSummary(View v) => new
    {
        id = v.Id.Value,
        name = v.Name,
        viewType = v.ViewType.ToString(),
        sheetNumber = (v as ViewSheet)?.SheetNumber,
    };

    private static object ActivateView(UIDocument ui, long? id, string? name)
    {
        var doc = ui.Document;
        View view;
        if (id is long i)
        {
            view = doc.GetElement(new ElementId(i)) as View ?? throw new ToolException($"No view {i}.");
        }
        else
        {
            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v.CanBePrinted).ToList();
            var exact = views.Where(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)
                                         || (v is ViewSheet s && string.Equals(s.SheetNumber, name, StringComparison.OrdinalIgnoreCase))).ToList();
            if (exact.Count > 1)
                return new
                {
                    status = "ambiguous",
                    message = $"{exact.Count} views are named '{name}'. Ask which one, then call again with its id.",
                    candidates = exact.Select(ViewSummary).ToList(),
                };
            if (exact.Count == 0)
                return new
                {
                    status = "not_found",
                    message = $"No view named '{name}'.",
                    candidates = views.Where(v => v.Name.Contains(name!, StringComparison.OrdinalIgnoreCase)).Take(30).Select(ViewSummary).ToList(),
                };
            view = exact[0];
        }
        if (view.IsTemplate) throw new ToolException($"'{view.Name}' is a view template, which cannot be opened.");

        var before = ui.ActiveView;
        if (before?.Id == view.Id) return new { status = "unchanged", active = ViewSummary(view) };
        try
        {
            ui.ActiveView = view;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException e)
        {
            throw new ToolException($"Revit would not open '{view.Name}': {e.Message}");
        }
        var after = ui.ActiveView;
        if (after?.Id != view.Id)
            throw new ToolException($"Revit did not switch to '{view.Name}'. The active view is still '{after?.Name}'.");
        return new { status = "switched", from = before is null ? null : ViewSummary(before), active = ViewSummary(after) };
    }

    private static object Select(UIDocument ui, long[] ids, bool zoom)
    {
        var found = ids.Select(i => new ElementId(i)).Where(i => ui.Document.GetElement(i) is not null).ToList();
        ui.Selection.SetElementIds(found);
        if (zoom && found.Count > 0) ui.ShowElements(found);
        return new { selected = found.Count, notFound = ids.Except(found.Select(i => i.Value)).ToArray() };
    }

    private static object SetParameter(Document doc, long id, string name, string value)
    {
        var e = doc.GetElement(new ElementId(id)) ?? throw new ToolException($"No element {id}.");
        var p = e.LookupParameter(name) ?? throw new ToolException($"Element {id} has no parameter '{name}'.");
        if (p.IsReadOnly) throw new ToolException($"Parameter '{name}' is read-only.");
        if (p.StorageType is not (StorageType.String or StorageType.Double or StorageType.Integer))
            throw new ToolException($"Parameter '{name}' holds a {p.StorageType}, which this tool cannot set.");

        using var tx = new Transaction(doc, $"DF Bridge: set {name}");
        tx.Start();
        var ok = p.StorageType == StorageType.String ? p.Set(value) : p.SetValueString(value);
        if (!ok)
        {
            tx.RollBack();
            throw new ToolException($"Revit refused the value '{value}' for '{name}'.");
        }
        tx.Commit();
        return new { id, parameter = name, value = p.StorageType == StorageType.String ? p.AsString() : p.AsValueString() };
    }
}
