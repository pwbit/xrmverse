namespace Xrmd.Core;

/// <summary>
/// S.2e3c1 (Decision 2): what is left of the SDK message bridge. The model dispatch (<c>CoreOperations.ExecuteMessageAsync</c>) handed
/// it every core message whose body was still an SDK handler; since S.2f4 (Decision 3) the last of them, the six file messages, run on
/// the model (<c>CoreOperations.ExecuteFilesAsync</c>), and the bridge (its crossing of the request and of the nested delegate through
/// the chain mirror, and the SDK handler it called) is gone. A name that is no core message is refused by the model dispatch itself.
/// Only the test seam <see cref="Bridged"/> stays, empty (S.2f4 Decision 5); S.2f5 removes it.
/// </summary>
internal static class CoreSdkMessages
{
    /// <summary>
    /// The messages that went to their SDK handler (canonical case; looked up ignoring case): none since S.2f4 (Decision 5). The list
    /// held the messages whose bodies belonged to later steps (S.2e3c1 Decision 1) and shrank as each moved to the model: Tasks 3 to 6 of
    /// S.2e3c1; the six metadata reads (S.2e3c3b2b2 Decision 4); CalculateRollupField (S.2e4a Decision 6); the four duplicate messages
    /// (S.2e4b Decision 5); SendEmail and GetTrackingTokenEmail (S.2e4c2 Decision 4); ExecuteCosmosSqlQuery and the elastic Upsert
    /// (S.2e4d2 Decisions 2 and 3); the five audit messages (S.2f2 Decision 5); the six file messages (S.2f4 Decision 3). The probes
    /// that pin it stay until S.2f5 removes the seam or rules on it.
    /// </summary>
    public static IReadOnlySet<string> Bridged { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}
