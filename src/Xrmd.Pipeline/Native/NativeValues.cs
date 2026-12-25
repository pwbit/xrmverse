using Xrmd.Model.Records;
using Xrmd.Plugins;
using ApiRecord = Xrmd.Plugins.Record;
using ModelRecord = Xrmd.Model.Records.Record;

namespace Xrmd.Pipeline.Native;

/// <summary>
/// The values a native plug-in reads and writes (S.4a, Decision 10), converted from and to the model's: primitives, <see cref="Guid"/>,
/// <see cref="DateTime"/> and <c>byte[]</c> as themselves; <see cref="MoneyValue"/> and <see cref="Money"/>; <see cref="ChoiceValue"/>
/// and <see cref="Choice"/>; <see cref="ChoiceValues"/> and <see cref="ChoiceList"/>; <see cref="RecordReference"/> and
/// <see cref="RecordRef"/>; <see cref="RecordReferenceCollection"/> and <see cref="RecordRefList"/>; the model record and
/// <see cref="ApiRecord"/> (columns recursively); <see cref="RecordCollection"/> and <see cref="RecordList"/>;
/// <see cref="AliasedColumnValue"/> and <see cref="AliasedValue"/>. Any other model value has no API value.
/// </summary>
public static class NativeValues
{
    /// <summary>
    /// The API value of <paramref name="model"/>; false when it has none (a column selection, a query, metadata, any value of a type
    /// the API does not know). A record's or a collection's columns that have no API value are left out of its API value.
    /// </summary>
    public static bool TryToApi(object? model, out object? api) => TryToApi(model, null, out api);

    /// <summary>The model value of <paramref name="api"/> (<see cref="ToModel(object?, string)"/> naming it <c>value</c>).</summary>
    /// <exception cref="PluginException"><paramref name="api"/> is not an API value.</exception>
    public static object? ToModel(object? api) => ToModel(api, "value");

    /// <summary>The model value of <paramref name="api"/>, the value of <paramref name="key"/>.</summary>
    /// <exception cref="PluginException"><paramref name="api"/>, or a value it holds, is not an API value; the text names
    /// <paramref name="key"/> (or the column that holds it) and its type.</exception>
    public static object? ToModel(object? api, string key) => ToModel(api, key, null, null, null);

    /// <summary>True when <paramref name="model"/> has an API value (<see cref="TryToApi(object?, out object?)"/> would be true).</summary>
    internal static bool HasApiValue(object? model) => model switch
    {
        null or string or bool or int or long or double or decimal or Guid or DateTime or byte[] => true,
        MoneyValue or ChoiceValue or RecordReference or ModelRecord or RecordCollection => true,
        ChoiceValues choices => choices.All(c => c is not null),
        RecordReferenceCollection refs => refs.All(r => r is not null),
        AliasedColumnValue aliased => HasApiValue(aliased.Value),
        _ => false,
    };

    /// <summary>
    /// <see cref="TryToApi(object?, out object?)"/> with the links of a lend: a model record (or collection, or reference) that is
    /// linked to an API object is written into that same object, and every object converted is linked.
    /// </summary>
    internal static bool TryToApi(object? model, NativeLinks? links, out object? api)
    {
        switch (model)
        {
            case null or string or bool or int or long or double or decimal or Guid or DateTime or byte[]:
                api = model;
                return true;
            case MoneyValue money:
                api = new Money(money.Value);
                return true;
            case ChoiceValue choice:
                api = new Choice(choice.Value);
                return true;
            case ChoiceValues choices:
                if (!choices.All(c => c is not null))
                {
                    api = null;
                    return false;
                }

                var list = Linked(links, choices) as ChoiceList ?? Link(links, new ChoiceList(), choices);
                list.Clear();
                list.AddRange(choices.Select(c => new Choice(c.Value)));
                api = list;
                return true;
            case RecordReference reference:
                api = ToApiRef(reference, links);
                return true;
            case RecordReferenceCollection references:
                if (!references.All(r => r is not null))
                {
                    api = null;
                    return false;
                }

                // Refreshed in place when linked: the plug-in keeps the list it holds.
                var items = references.Select(r => ToApiRef(r, links)).ToList();
                var refs = Linked(links, references) as RecordRefList ?? Link(links, new RecordRefList(), references);
                refs.Clear();
                refs.AddRange(items);
                api = refs;
                return true;
            case ModelRecord record:
                api = ToApiRecord(record, links);
                return true;
            case RecordCollection collection:
                api = ToApiList(collection, links);
                return true;
            case AliasedColumnValue aliased:
                if (!TryToApi(aliased.Value, links, out var value))
                {
                    api = null;
                    return false;
                }

                api = Linked(links, aliased) is AliasedValue same && same.TableName == aliased.EntityLogicalName
                      && same.Column == aliased.AttributeLogicalName && ReferenceEquals(same.Value, value)
                    ? same
                    : Link(links, new AliasedValue(aliased.EntityLogicalName, aliased.AttributeLogicalName, value), aliased);
                return true;
            default:
                api = null;
                return false;
        }
    }

    /// <summary>
    /// The model value of <paramref name="api"/>. <paramref name="existing"/> is the model value the key holds now: an unchanged value
    /// keeps that very object. An API object linked to a model object is written into it (a record per the read-back rule of
    /// <see cref="WriteRecord"/>). <paramref name="path"/> holds the API objects being converted, so a value that holds itself is
    /// refused rather than followed.
    /// </summary>
    internal static object? ToModel(object? api, string key, NativeLinks? links, object? existing, HashSet<object>? path)
    {
        switch (api)
        {
            case null:
                return null;
            case string or bool or int or long or double or decimal or Guid or DateTime or byte[]:
                return Equals(api, existing) ? existing : api;
            case Money money:
                return existing is MoneyValue m && m.Value == money.Value ? existing : new MoneyValue(money.Value);
            case Choice choice:
                return existing is ChoiceValue c && c.Value == choice.Value ? existing : new ChoiceValue(choice.Value);
            case ChoiceList choices:
            {
                if (existing is ChoiceValues old && old.Count == choices.Count
                    && old.Select((c, i) => c is not null && c.Value == choices[i].Value).All(x => x))
                    return LinkModel(links, choices, old);
                var model = new ChoiceValues();
                model.AddRange(choices.Select(c => new ChoiceValue(c.Value)));
                // Linked, so that a refresh after a call writes into the list the plug-in holds.
                return LinkModel(links, choices, model);
            }

            case RecordRef reference:
                return ToModelRef(reference, links, existing);
            case RecordRefList references:
            {
                Enter(api, key, ref path);
                try
                {
                    var old = existing as RecordReferenceCollection;
                    var items = references.Select((r, i) =>
                        r is null ? null : ToModelRef(r, links, old is not null && i < old.Count ? old[i] : null)).ToList();
                    if (old is not null && old.Count == items.Count && items.Select((r, i) => ReferenceEquals(r, old[i])).All(x => x))
                        return LinkModel(links, references, old);

                    var model = new RecordReferenceCollection();
                    model.AddRange(items!);
                    // Linked, so that a refresh after a call writes into the list the plug-in holds.
                    return LinkModel(links, references, model);
                }
                finally
                {
                    path!.Remove(api);
                }
            }

            case ApiRecord record:
            {
                Enter(api, key, ref path);
                try
                {
                    if (Linked(links, record) is ModelRecord target)
                    {
                        WriteRecord(record, target, links, path);
                        return target;
                    }

                    // A record the plug-in made: linked, so that a refresh after a call writes into the object it holds.
                    var model = LinkModel(links, record, new ModelRecord(record.TableName, record.Id));
                    foreach (var (column, value) in record) model.Attributes[column] = ToModel(value, column, links, null, path);
                    return model;
                }
                finally
                {
                    path!.Remove(api);
                }
            }

            case RecordList list:
            {
                Enter(api, key, ref path);
                try
                {
                    var records = list.Select(r => r is null ? null : (ModelRecord?)ToModel(r, key, links, null, path)).ToList();
                    if (Linked(links, list) is RecordCollection collection)
                    {
                        collection.Records = records!;
                        return collection;
                    }

                    // A list the plug-in made: linked, as a record it made.
                    return LinkModel(links, list, new RecordCollection
                    {
                        EntityName = list.TableName, MoreRecords = list.MoreRecords, PagingCookie = list.PagingCookie, Records = records!,
                    });
                }
                finally
                {
                    path!.Remove(api);
                }
            }

            case AliasedValue aliased:
            {
                Enter(api, key, ref path);
                try
                {
                    var origin = Linked(links, aliased) as AliasedColumnValue;
                    var value = ToModel(aliased.Value, key, links, origin?.Value, path);
                    return origin is not null && origin.EntityLogicalName == aliased.TableName
                                              && origin.AttributeLogicalName == aliased.Column && ReferenceEquals(origin.Value, value)
                        ? origin
                        : new AliasedColumnValue(aliased.TableName, aliased.Column, value);
                }
                finally
                {
                    path!.Remove(api);
                }
            }

            default:
                throw new PluginException(
                    $"The value of '{key}' has type {api.GetType().FullName}, which a native plug-in cannot pass; use one of the types of Xrmd.Plugins.");
        }
    }

    /// <summary>
    /// Writes <paramref name="view"/> into the model record <paramref name="model"/> in place (S.4a, Decision 10): a column the view
    /// holds is written (converted); a column the view does not hold is kept when its model value has no API value (it was hidden)
    /// and removed otherwise; the id is the view's. The table name, formatted values, key attributes, row version and related records
    /// are untouched.
    /// </summary>
    internal static void WriteRecord(ApiRecord view, ModelRecord model, NativeLinks? links, HashSet<object>? path = null)
    {
        model.Id = view.Id;
        foreach (var column in model.Attributes.Keys.ToList())
        {
            var current = model.Attributes[column];
            if (view.Contains(column)) model.Attributes[column] = ToModel(view[column], column, links, current, path);
            else if (HasApiValue(current)) model.Attributes.Remove(column);
        }

        foreach (var (column, value) in view)
            if (!model.Attributes.ContainsKey(column)) model.Attributes[column] = ToModel(value, column, links, null, path);
    }

    private static void Enter(object api, string key, ref HashSet<object>? path)
    {
        path ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (!path.Add(api))
            throw new PluginException($"The value of '{key}' contains itself, which a native plug-in cannot pass.");
    }

    private static RecordRef ToApiRef(RecordReference reference, NativeLinks? links) =>
        Linked(links, reference) is RecordRef same && same.TableName == reference.LogicalName && same.Id == reference.Id
                                 && same.Name == reference.Name
            ? same
            : Link(links, new RecordRef(reference.LogicalName, reference.Id) { Name = reference.Name }, reference);

    private static RecordReference ToModelRef(RecordRef reference, NativeLinks? links, object? existing)
    {
        static bool Same(RecordReference? m, RecordRef r) => m is not null && m.LogicalName == r.TableName && m.Id == r.Id && m.Name == r.Name;
        if (Linked(links, reference) is RecordReference origin && Same(origin, reference)) return origin;
        if (existing is RecordReference old && Same(old, reference)) return old;
        return new RecordReference { LogicalName = reference.TableName, Id = reference.Id, Name = reference.Name };
    }

    private static ApiRecord ToApiRecord(ModelRecord record, NativeLinks? links)
    {
        if (Linked(links, record) is ApiRecord same && same.TableName == (record.LogicalName ?? ""))
        {
            // Refreshed in place: the plug-in keeps the object it holds.
            same.Id = record.Id;
            foreach (var column in same.Columns.ToList())
                if (!record.Attributes.TryGetValue(column, out var value) || !HasApiValue(value)) same.Remove(column);
            foreach (var (column, value) in record.Attributes)
                if (TryToApi(value, links, out var api)) same[column] = api;
            return same;
        }

        var result = Link(links, new ApiRecord(record.LogicalName ?? "", record.Id), record);
        foreach (var (column, value) in record.Attributes)
            if (TryToApi(value, links, out var api)) result[column] = api;
        return result;
    }

    private static RecordList ToApiList(RecordCollection collection, NativeLinks? links)
    {
        // A null record stays in its place, so that an untouched list reads back as it was.
        var records = collection.Records.Select(r => r is null ? null! : ToApiRecord(r, links));
        if (Linked(links, collection) is RecordList same && same.TableName == collection.EntityName
            && same.MoreRecords == collection.MoreRecords && same.PagingCookie == collection.PagingCookie)
        {
            var items = records.ToList();
            same.Clear();
            same.AddRange(items);
            return same;
        }

        var list = Link(links, new RecordList
        {
            TableName = collection.EntityName, MoreRecords = collection.MoreRecords, PagingCookie = collection.PagingCookie,
        }, collection);
        list.AddRange(records);
        return list;
    }

    private static object? Linked(NativeLinks? links, object value) => links?.Linked(value);

    private static T Link<T>(NativeLinks? links, T api, object model) where T : class
    {
        links?.Link(api, model);
        return api;
    }

    private static T LinkModel<T>(NativeLinks? links, object api, T model) where T : class
    {
        links?.Link(api, model);
        return model;
    }
}

/// <summary>
/// The objects of one lend of a native view (S.4a, Decision 10): each API object made from a model object and the other way round,
/// by reference, so that a read-back writes into the model objects it came from and a refresh into the view objects the plug-in holds.
/// </summary>
internal sealed class NativeLinks
{
    private readonly Dictionary<object, object> _links = new(ReferenceEqualityComparer.Instance);

    /// <summary>Links <paramref name="api"/> and <paramref name="model"/> both ways.</summary>
    public void Link(object api, object model)
    {
        _links[api] = model;
        _links[model] = api;
    }

    /// <summary>The object linked to <paramref name="value"/> (its model object, or its API object), or null.</summary>
    public object? Linked(object value) => _links.GetValueOrDefault(value);
}
