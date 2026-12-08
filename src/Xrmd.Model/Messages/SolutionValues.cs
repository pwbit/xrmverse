namespace Xrmd.Model.Messages;

/// <summary>
/// The model value of an open complex parameter whose properties xrmverse does not read: only its presence counts (S.2f6c5c,
/// Decision 3). It stands for the Web API's <c>LayerDesiredOrder</c> and <c>ExportComponentsParams</c> parameters and for each item of
/// the <c>SolutionComponentOptions</c> of a <c>SolutionParameters</c>; <see cref="WireType"/> is the Web API type's unqualified name.
/// </summary>
public sealed class OpaqueValue(string wireType)
{
    /// <summary>The unqualified name of the Web API type the value was read as (<c>LayerDesiredOrder</c>, <c>ExportComponentsParams</c>,
    /// <c>SolutionComponentOption</c>).</summary>
    public string WireType { get; } = wireType;
}

/// <summary>
/// The model value of the Web API's <c>SolutionParameters</c> parameter of the solution import messages, as far as the Web API reads it:
/// the staged upload id and the component options (S.2f6c5c, Decision 3). <c>DeployMissingPackagesBeforeSolutionImport</c> set to true
/// and <c>PackageHistoryReference</c> are refused by the Web API's reader itself and have no property here. An instance with no property
/// set, an empty <see cref="StagedUploadId"/> or an empty <see cref="ComponentOptions"/> holds no value.
/// </summary>
public sealed class SolutionStagingValue
{
    /// <summary>The <c>StageSolutionUploadId</c>; null when the body does not give one.</summary>
    public Guid? StagedUploadId { get; set; }

    /// <summary>The <c>SolutionComponentOptions</c>, one <see cref="OpaqueValue"/> per item; null when the body does not give them. An
    /// empty list counts as no value when it implements the non-generic <see cref="System.Collections.ICollection"/> (a
    /// <see cref="List{T}"/> or an array).</summary>
    public IList<OpaqueValue>? ComponentOptions { get; set; }
}
