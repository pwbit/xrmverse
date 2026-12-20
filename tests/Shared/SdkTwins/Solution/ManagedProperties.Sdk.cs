namespace Xrmd.Solution.Layers;

/// <summary>The test copy of the SDK twin of <see cref="ManagedProperties"/> (S.2i2a, Decision 4).</summary>
internal static class SdkManagedProperties
{
    /// <summary>
    /// True when <paramref name="given"/> holds a label whose text differs from <paramref name="current"/>'s in its language
    /// (a new display name, ruling M13 <c>IsRenameable</c>); a label not given is no change.
    /// </summary>
    public static bool Renamed(Microsoft.Xrm.Sdk.Label? given, Microsoft.Xrm.Sdk.Label? current)
    {
        if (given is null) return false;
        var labels = (given.LocalizedLabels ?? []).Append(given.UserLocalizedLabel).OfType<Microsoft.Xrm.Sdk.LocalizedLabel>();
        return labels.Any(l => !string.Equals(l.Label ?? "",
            (current?.LocalizedLabels ?? []).FirstOrDefault(c => c.LanguageCode == l.LanguageCode)?.Label ?? "", StringComparison.Ordinal));
    }
}
