namespace Xrmd.Schema.Apps;

/// <summary>What an <see cref="AppReference"/> names.</summary>
public enum AppReferenceKind
{
    /// <summary>A table declared <c>existing: true</c>.</summary>
    Table,

    /// <summary>A column of an existing table that the definition does not add (a field, a view column, a filter or a sort).</summary>
    Column,

    /// <summary>A subgrid relationship the definition's own lookups do not make.</summary>
    Relationship,

    /// <summary>A security role of the app that the definition does not define.</summary>
    Role,

    /// <summary>A view of the subgrid's table that the definition does not define (<c>Table</c> is the subgrid's table).</summary>
    View,

    /// <summary>The target of a lookup column that is neither a table of the definition nor a standard table.</summary>
    LookupTarget,
}

/// <summary>
/// Something an app definition names that the reader cannot resolve offline (X.15b): the organization settles it (<c>--profile</c>).
/// </summary>
/// <param name="Kind">What is named.</param>
/// <param name="Table">The table it belongs to or is used on; empty for <see cref="AppReferenceKind.Role"/>.</param>
/// <param name="Name">The table, column, relationship, role or lookup target name as written.</param>
/// <param name="Line">Line of the name in the definition (1-based).</param>
/// <param name="Column">Column of the name in the definition (1-based).</param>
public sealed record AppReference(AppReferenceKind Kind, string Table, string Name, int Line, int Column);
