using System.Globalization;
using Xrmd.Pipeline.Native;
using Xrmd.Pipeline.Sandbox;
using Xrmd.Plugins;

// Child process of SdkInspectorAnswersTests and NativeQueryMapTests.
// Usage: Xrmd.Pipeline.CheckProbe <assembly file> <type name>...
//   Writes one line per type name: "<type name> <IsPluginType> <IsWorkflowActivityType>".
// Usage: Xrmd.Pipeline.CheckProbe --query <shape>...
//   Maps the typed query of each shape (QueryShapes) and writes one line per shape: "<shape> mapped" or
//   "<shape> refused 0x<code> <message>".
// Exit code 0: every check answered; 1: a check threw (the exception is written to standard error); 64: wrong arguments.
if (args.Length >= 2 && args[0] == "--query")
{
    try
    {
        foreach (var shape in args.Skip(1))
        {
            try
            {
                NativeQueryMap.ToModel(QueryShapes.Of(shape));
                Console.WriteLine(shape + " mapped");
            }
            catch (RecordServiceException ex)
            {
                Console.WriteLine($"{shape} refused 0x{ex.ErrorCode.ToString("x8", CultureInfo.InvariantCulture)} {ex.Message}");
            }
        }

        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex);
        return 1;
    }
}

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: Xrmd.Pipeline.CheckProbe <assembly file> <type name>...");
    return 64;
}

var content = File.ReadAllBytes(args[0]);
var loader = new PluginAssemblyLoader();
try
{
    foreach (var typeName in args.Skip(1))
        Console.WriteLine($"{typeName} {loader.IsPluginType(content, typeName)} {PluginAssemblyLoader.IsWorkflowActivityType(content, typeName)}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

/// <summary>Typed queries whose filters or joins contain themselves.</summary>
internal static class QueryShapes
{
    public static Query Of(string shape)
    {
        var query = new Query("contact");
        switch (shape)
        {
            case "filter-in-itself":
                query.Filter.Filters.Add(query.Filter);
                break;
            case "filter-in-a-nested-filter":
                var inner = new Filter();
                query.Filter.Filters.Add(inner);
                inner.Filters.Add(query.Filter);
                break;
            case "filter-in-a-join-filter":
                var filtered = new Join("account", "parentcustomerid", "accountid");
                filtered.Filter.Filters.Add(filtered.Filter);
                query.Joins.Add(filtered);
                break;
            case "join-in-itself":
                var join = new Join("account", "parentcustomerid", "accountid");
                join.Joins.Add(join);
                query.Joins.Add(join);
                break;
            case "join-in-a-nested-join":
                var outer = new Join("account", "parentcustomerid", "accountid");
                var nested = new Join("contact", "primarycontactid", "contactid");
                outer.Joins.Add(nested);
                nested.Joins.Add(outer);
                query.Joins.Add(outer);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown query shape.");
        }

        return query;
    }
}
