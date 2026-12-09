using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using DFRevit.Bridge;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DFRevit.Addin;

/// <summary>
/// Compiles a C# method body and runs it on Revit's thread, read-only: it runs inside a transaction (in a transaction
/// group) that is always rolled back, so whatever it changes is undone. The code must not start transactions of its
/// own, in either mode: Revit refuses them while the bridge's is open, so none can be left open. Roslyn is
/// the version Rhino 8 ships (4.6.0), so the two can share one copy in Revit's process.
/// </summary>
internal static class CodeRunner
{
    private const int MaxResultChars = 100_000;

    private const string Prefix =
        "using System; using System.Collections.Generic; using System.Linq; using Autodesk.Revit.DB; using Autodesk.Revit.UI;\n" +
        "public static class Snippet { public static object Run(UIApplication app, UIDocument uidoc, Document doc) {\n" +
        "#line 1\n";

    private const string Suffix = "\n} }";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        MaxDepth = 16,
    };

    private static List<MetadataReference>? _references;

    /// <param name="write">Null to run read-only; otherwise the name of the one transaction the code runs in, which is
    /// committed, so its changes are kept as one undo step.</param>
    public static async Task<object?> Run(RevitDispatcher revit, string code, string? write, CancellationToken ct)
    {
        // Compiling needs no Revit API, so it stays off Revit's thread.
        var image = await Task.Run(() => Compile(code), ct);
        return await revit.Run<object?>(app => Execute(app, image, write), ct);
    }

    private static byte[] Compile(string code)
    {
        var tree = CSharpSyntaxTree.ParseText(Prefix + code + Suffix, new CSharpParseOptions(LanguageVersion.Latest));
        var compilation = CSharpCompilation.Create(
            "DFRevitSnippet" + Guid.NewGuid().ToString("N"),
            [tree],
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        if (!emitted.Success)
        {
            var errors = emitted.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Take(10)
                .Select(d => $"line {d.Location.GetMappedLineSpan().StartLinePosition.Line + 1}: {d.GetMessage()}");
            throw new ToolException("The code does not compile. It is the body of a method that must return a value.\n" + string.Join("\n", errors));
        }
        return stream.ToArray();
    }

    /// <summary>Every assembly loaded in Revit's process, so the code can use what Revit and its add-ins use.</summary>
    private static List<MetadataReference> References() =>
        _references ??= AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .GroupBy(a => a.GetName().Name)
            .Select(g => (MetadataReference)MetadataReference.CreateFromFile(g.First().Location))
            .ToList();

    private static object? Execute(UIApplication app, byte[] image, string? write)
    {
        var uidoc = app.ActiveUIDocument;
        var doc = uidoc?.Document;
        var context = new AssemblyLoadContext("DFRevitSnippet", isCollectible: true);
        try
        {
            var run = context.LoadFromStream(new MemoryStream(image)).GetType("Snippet")!.GetMethod("Run")!;
            object? result;
            if (write is not null)
            {
                if (doc is null) throw new ToolException("No document is open in Revit.");
                using var tx = new Transaction(doc, "DF Bridge: " + write);
                if (tx.Start() != TransactionStatus.Started) throw new ToolException("Revit would not start a transaction, so the code did not run.");
                try
                {
                    result = Invoke(run, app, uidoc, doc);
                    // Read the result while the changes are in place, then keep them.
                    var json = ToJson(result);
                    if (tx.Commit() != TransactionStatus.Committed) throw new ToolException("Revit did not commit the changes.");
                    return json;
                }
                finally { if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack(); }
            }
            if (doc is null || doc.IsReadOnly)
            {
                result = Invoke(run, app, uidoc, doc);
            }
            else
            {
                // The code runs inside a transaction the bridge opens and rolls back, so it can change the model to try
                // something out and nothing is kept. The code cannot start a transaction of its own (Revit refuses one
                // while another is open), so it cannot leave one open either: a transaction left open when the group
                // below is rolled back breaks Revit's undo, and Revit then crashes.
                using var group = new TransactionGroup(doc, "DF Bridge: read-only code");
                if (group.Start() != TransactionStatus.Started)
                    throw new ToolException("Revit would not start the transaction group that keeps the code read-only, so it did not run.");
                try
                {
                    using var tx = new Transaction(doc, "DF Bridge: read-only code");
                    if (tx.Start() != TransactionStatus.Started)
                        throw new ToolException("Revit would not start the transaction that keeps the code read-only, so it did not run.");
                    try
                    {
                        result = Invoke(run, app, uidoc, doc);
                        // Read the result while any changes are in place, as a write does, then undo them.
                        var json = ToJson(result);
                        return json;
                    }
                    finally { if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack(); }
                }
                finally { if (group.HasStarted() && !group.HasEnded()) group.RollBack(); }
            }
            // Revit objects can be read only on this thread, so the result is turned into JSON here.
            return ToJson(result);
        }
        finally
        {
            context.Unload();
        }
    }

    private static object? Invoke(MethodInfo run, UIApplication app, UIDocument? uidoc, Document? doc)
    {
        try { return run.Invoke(null, [app, uidoc, doc]); }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw new ToolException($"The code threw {e.InnerException.GetType().Name}: {e.InnerException.Message}");
        }
    }

    private static JsonNode? ToJson(object? result)
    {
        string text;
        try { text = JsonSerializer.Serialize(result, Json); }
        catch (Exception) { text = JsonSerializer.Serialize(result?.ToString()); } // a Revit object that will not serialize
        if (text.Length > MaxResultChars)
            throw new ToolException($"The result is {text.Length:N0} characters, more than {MaxResultChars:N0}. Return less, such as a count, a page or chosen fields.");
        return JsonNode.Parse(text);
    }
}
