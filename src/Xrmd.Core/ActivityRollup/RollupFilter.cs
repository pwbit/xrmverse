using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Xrmd.Abstractions;
using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Metadata;
using Xrmd.Model.Query;
using Xrmd.Query;
using Xrmd.Query.FetchXml;
using Xrmd.Query.Model;

namespace Xrmd.Core.ActivityRollup;

/// <summary>
/// X.19b task 1: the <c>Filter</c> parameter of <c>xrmverse_RetrieveActivityRollup</c>, one FetchXML <c>&lt;filter&gt;</c> element over
/// <c>activitypointer</c> attributes, the same tree the timeline builds (<c>toFetchFilter</c>). Only <c>filter</c>, <c>condition</c> and
/// <c>value</c> elements, no namespace and no <c>entityname</c>: the filter names columns of the pointer row only, so it can narrow the page
/// but never join another table. The page ANDs it with the rollup scope and the keyset (<see cref="RollupActivityQuery"/>); it never
/// replaces them, and the page is read as the caller whatever it says (review focus 1).
/// </summary>
/// <remarks>
/// The element is parsed by the FetchXML parser (<see cref="FetchXmlParser"/>) inside <c>&lt;fetch&gt;&lt;entity
/// name="activitypointer"&gt;</c>, so the operators and their values are FetchXML's; its values stay text, converted by the query compiler
/// as for any FetchXML. Every refusal is T-Filter (400): <see cref="Refusal"/> with a reason.
/// </remarks>
public static class RollupFilter
{
    /// <summary>The longest filter text.</summary>
    public const int MaxLength = 65536;

    /// <summary>The deepest nesting of the filter's own <c>filter</c> elements: the page puts it one level under its criteria, and a
    /// query nests at most <see cref="QueryLimits.MaxFilterDepth"/> levels.</summary>
    public const int MaxDepth = QueryLimits.MaxFilterDepth - 1;

    /// <summary>What T-Filter names by default: the request's own <c>Filter</c>.</summary>
    public const string FilterParameter = "The Filter parameter";

    /// <summary>T-Filter: the refusal of <paramref name="subject"/> (X.19b task 2: <c>The Filter of the count '{key}'</c> for a count's
    /// filter) with <paramref name="reason"/>.</summary>
    public static XrmdFaultException Refusal(string reason, string subject = FilterParameter) =>
        XrmdFaultException.InvalidArgument($"{subject} must be one FetchXML <filter> element on activitypointer: {reason}.");

    /// <summary>The binding of the filter in a cursor: lowercase hex SHA-256 of its UTF-8 text; the empty string without a filter.</summary>
    public static string Hash(string? fetchFilter) =>
        fetchFilter is null ? "" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fetchFilter)));

    /// <summary>
    /// The filter of <paramref name="fetchFilter"/> as a model filter, its conditions on the root (no entity name), their values as text.
    /// </summary>
    /// <exception cref="XrmdFaultException">T-Filter (400): too long, not well-formed XML, an XML namespace, a root other than
    /// <c>filter</c>, another element or one out of place, a condition with <c>entityname</c>, filters nested deeper than
    /// <see cref="MaxDepth"/>, or what the FetchXML parser refuses (an unknown operator or filter type, a missing attribute).</exception>
    /// <param name="fetchFilter">The filter text.</param>
    /// <param name="subject">What the refusals name (<see cref="Refusal"/>).</param>
    public static QueryFilter Parse(string fetchFilter, string subject = FilterParameter)
    {
        ArgumentNullException.ThrowIfNull(fetchFilter);
        XrmdFaultException Refusal(string reason) => RollupFilter.Refusal(reason, subject);
        if (fetchFilter.Length > MaxLength) throw Refusal($"it is longer than {MaxLength} characters");

        XElement root;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(fetchFilter), settings);
            root = XDocument.Load(reader).Root ?? throw Refusal("it is not well-formed XML");
        }
        catch (XmlException)
        {
            throw Refusal("it is not well-formed XML");
        }
        if (root.DescendantsAndSelf().Any(e => e.Name.Namespace != XNamespace.None)
            || root.DescendantsAndSelf().SelectMany(e => e.Attributes()).Any(a => a.IsNamespaceDeclaration || a.Name.Namespace != XNamespace.None))
            throw Refusal("it uses an XML namespace");
        if (root.Name.LocalName != "filter") throw Refusal($"its root element is '{root.Name.LocalName}', not 'filter'");
        Check(root, 1, subject);

        FilterNode node;
        try
        {
            var fetch = new XElement("fetch", new XElement("entity", new XAttribute("name", ActivitySchema.Pointer), root));
            node = FetchXmlParser.Parse(fetch.ToString(SaveOptions.DisableFormatting)).Root.Filter;
        }
        catch (XrmdValidationException ex)
        {
            throw Refusal(ex.Message.TrimEnd('.'));
        }
        return ToQueryFilter(node);
    }

    /// <summary>The attribute names of the conditions of <paramref name="filter"/>, at every level.</summary>
    public static IEnumerable<string> Attributes(QueryFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        foreach (var condition in filter.Conditions) yield return condition.AttributeName!;
        foreach (var child in filter.Filters)
        foreach (var name in Attributes(child))
            yield return name;
    }

    /// <summary>A <c>filter</c> holds <c>filter</c> and <c>condition</c>; a <c>condition</c> holds <c>value</c> and has no <c>entityname</c>;
    /// a <c>value</c> holds text only.</summary>
    private static void Check(XElement filter, int depth, string subject)
    {
        if (depth > MaxDepth) throw Refusal($"its filters are nested more than {MaxDepth} levels deep", subject);
        foreach (var child in filter.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "filter":
                    Check(child, depth + 1, subject);
                    break;
                case "condition":
                    if (child.Attribute("entityname") is not null) throw Refusal("a condition names another entity ('entityname')", subject);
                    foreach (var value in child.Elements())
                    {
                        if (value.Name.LocalName != "value") throw NotAllowed(value, subject);
                        if (value.Elements().FirstOrDefault() is { } inner) throw NotAllowed(inner, subject);
                    }
                    break;
                default:
                    throw NotAllowed(child, subject);
            }
        }
    }

    private static XrmdFaultException NotAllowed(XElement e, string subject) => Refusal($"the element '{e.Name.LocalName}' is not allowed", subject);

    /// <summary>T-Filter (naming <paramref name="subject"/>) when a condition of <paramref name="filter"/> names a column that
    /// <paramref name="pointer"/> does not have (case-insensitive).</summary>
    internal static void DemandColumns(QueryFilter filter, TableDefinition pointer, string subject = FilterParameter)
    {
        foreach (var column in Attributes(filter))
            if (pointer.Attributes?.Any(a => string.Equals(a.LogicalName, column, StringComparison.OrdinalIgnoreCase)) != true)
                throw Refusal($"'{column}' is not a column of {ActivitySchema.Pointer}", subject);
    }

    private static QueryFilter ToQueryFilter(FilterNode node)
    {
        var filter = new QueryFilter { Logic = node.Operator };
        foreach (var c in node.Conditions)
            filter.Conditions.Add(new QueryCondition { AttributeName = c.Attribute, Operator = c.Operator, Values = [.. c.Values] });
        foreach (var child in node.Filters) filter.Filters.Add(ToQueryFilter(child));
        return filter;
    }
}
