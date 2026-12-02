using Xrmd.Core.Errors;
using Xrmd.Metadata;
using Xrmd.Model.Records;

namespace Xrmd.Core.Mail;

/// <summary>How an accepted email server profile sends: over SMTP, or through Microsoft Graph.</summary>
public enum MailProviderKind
{
    /// <summary>IMAP/SMTP profile (server type 4) with Basic authentication.</summary>
    Smtp,

    /// <summary>Exchange Online profile (server type 0) with OAuth through Microsoft Entra ID.</summary>
    Graph,
}

/// <summary>
/// The profiles xrmverse accepts (plan 4.1b): SMTP is server type 4 with outgoing protocol Basic (Auto Detect is stored as Basic)
/// and credentials by a user or queue, or in the profile; Graph is server type 0 with outgoing protocol OAuth, credentials through
/// Microsoft Entra ID and a Public or Automatic authority. The incoming side (plan 4.1c) accepts the same: IMAP is Basic (Auto Detect is
/// stored as Basic) with credentials by a user or queue or in the profile; Graph is OAuth with Microsoft Entra ID, an absent value taking
/// the outgoing one. Anything else is a 400 that names the value.
/// </summary>
/// <remarks>That Exchange Online is server type 0 is from memory, not from Learn (the Learn pages list the values only): checklist 2.</remarks>
public static class ProfileRules
{
    /// <summary>The columns the rules read.</summary>
    public static readonly IReadOnlyList<string> Columns =
        [
            "servertype", "outgoingauthenticationprotocol", "outgoingcredentialretrieval", "serverauthority",
            "incomingauthenticationprotocol", "incomingcredentialretrieval",
        ];

    private static readonly Dictionary<int, string> ServerTypes = new()
    {
        [0] = "Exchange Server", [1] = "Other (POP3/SMTP)", [2] = "Exchange Server (Hybrid)", [3] = "Exchange Online (Hybrid)", [4] = "IMAP/SMTP",
    };

    private static readonly Dictionary<int, string> Protocols = new()
    {
        [0] = "Auto Detect", [1] = "Negotiate", [2] = "NTLM", [3] = "Basic", [4] = "OAuth",
    };

    private static readonly Dictionary<int, string> Retrievals = new()
    {
        [0] = "by a user or queue", [1] = "in the profile", [2] = "server to server", [3] = "Windows", [4] = "anonymous",
        [5] = "Gmail OAuth", [6] = "HMA", [7] = "OAuth with Microsoft Entra ID", [8] = "PPMI",
    };

    private static readonly Dictionary<int, string> Authorities = new() { [0] = "Public", [1] = "US Government", [2] = "China", [3] = "Automatic" };

    /// <summary>
    /// Checks the profile <paramref name="merged"/> (the stored row with the change applied) and tells how it sends. An absent
    /// protocol, credential retrieval or authority counts as its column default (0). An SMTP profile with Auto Detect is stored as
    /// Basic: <paramref name="merged"/>'s protocol is set to it.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 <c>InvalidArgument</c> for a profile xrmverse does not support.</exception>
    public static MailProviderKind Validate(Record merged)
    {
        ArgumentNullException.ThrowIfNull(merged);
        var name = merged.GetValue<string>("name") ?? merged.Id.ToString();
        var serverType = Value(merged, "servertype") ?? throw Refused(name, "server type is required");
        var protocol = Value(merged, "outgoingauthenticationprotocol") ?? MailSchema.ProtocolAutoDetect;
        var retrieval = Value(merged, "outgoingcredentialretrieval") ?? MailSchema.CredentialsByUserOrQueue;
        var authority = Value(merged, "serverauthority") ?? MailSchema.AuthorityPublic;

        switch (serverType)
        {
            case MailSchema.ServerTypeImapSmtp:
                if (protocol is not (MailSchema.ProtocolBasic or MailSchema.ProtocolAutoDetect))
                    throw Refused(name, $"outgoing authentication protocol {Describe(Protocols, protocol)} is not supported for SMTP; use Basic (3)");
                if (retrieval is not (MailSchema.CredentialsByUserOrQueue or MailSchema.CredentialsInProfile))
                    throw Refused(name, $"outgoing credential retrieval {Describe(Retrievals, retrieval)} is not supported for SMTP; use 0 (by a user or queue) or 1 (in the profile)");
                merged["outgoingauthenticationprotocol"] = new ChoiceValue(MailSchema.ProtocolBasic);
                var incomingProtocol = Value(merged, "incomingauthenticationprotocol");
                if (incomingProtocol is not (null or MailSchema.ProtocolBasic or MailSchema.ProtocolAutoDetect))
                    throw Refused(name, $"incoming authentication protocol {Describe(Protocols, incomingProtocol.Value)} is not supported for SMTP; use Basic (3)");
                var incomingRetrieval = Value(merged, "incomingcredentialretrieval");
                if (incomingRetrieval is not (null or MailSchema.CredentialsByUserOrQueue or MailSchema.CredentialsInProfile))
                    throw Refused(name, $"incoming credential retrieval {Describe(Retrievals, incomingRetrieval.Value)} is not supported for SMTP; use 0 (by a user or queue) or 1 (in the profile)");
                if (incomingProtocol is MailSchema.ProtocolAutoDetect) merged["incomingauthenticationprotocol"] = new ChoiceValue(MailSchema.ProtocolBasic);
                return MailProviderKind.Smtp;
            case MailSchema.ServerTypeExchange:
                if (protocol != MailSchema.ProtocolOAuth)
                    throw Refused(name, $"outgoing authentication protocol {Describe(Protocols, protocol)} is not supported for Microsoft Graph; use OAuth (4)");
                if (retrieval != MailSchema.CredentialsEntraOAuth)
                    throw Refused(name, $"outgoing credential retrieval {Describe(Retrievals, retrieval)} is not supported for Microsoft Graph; use 7 (OAuth with Microsoft Entra ID)");
                if (authority is not (MailSchema.AuthorityPublic or MailSchema.AuthorityAutomatic))
                    throw Refused(name, $"server authority {Describe(Authorities, authority)} is not supported; use 0 (Public) or 3 (Automatic)");
                var graphProtocol = Value(merged, "incomingauthenticationprotocol") ?? protocol;
                if (graphProtocol != MailSchema.ProtocolOAuth)
                    throw Refused(name, $"incoming authentication protocol {Describe(Protocols, graphProtocol)} is not supported for Microsoft Graph; use OAuth (4)");
                var graphRetrieval = Value(merged, "incomingcredentialretrieval") ?? retrieval;
                if (graphRetrieval != MailSchema.CredentialsEntraOAuth)
                    throw Refused(name, $"incoming credential retrieval {Describe(Retrievals, graphRetrieval)} is not supported for Microsoft Graph; use 7 (OAuth with Microsoft Entra ID)");
                merged["incomingauthenticationprotocol"] = new ChoiceValue(graphProtocol);
                merged["incomingcredentialretrieval"] = new ChoiceValue(graphRetrieval);
                return MailProviderKind.Graph;
            default:
                throw Refused(name, $"server type {Describe(ServerTypes, serverType)} is not supported; use 4 (IMAP/SMTP) for SMTP or 0 (Exchange Server) for Microsoft Graph");
        }
    }

    /// <summary>The columns whose settled values <see cref="Apply"/> writes back, in that order.</summary>
    private static readonly string[] SettledColumns = ["outgoingauthenticationprotocol", "incomingauthenticationprotocol", "incomingcredentialretrieval"];

    /// <summary>
    /// The rules on <paramref name="row"/> as the profile will be: the stored profile (<paramref name="stored"/>, none on a Create) with the
    /// change on top (<see cref="Validate"/>). The values the rules settle on (an SMTP profile's Auto Detect stored as Basic, an absent
    /// Graph incoming side taking the outgoing one) are written to <paramref name="row"/> when they differ from the stored ones; nothing
    /// is written when the rules refuse the profile. A row of another table is left alone.
    /// </summary>
    /// <exception cref="XrmdFaultException">400 <c>InvalidArgument</c> for a profile xrmverse does not support.</exception>
    public static void Apply(Record row, Record? stored)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.LogicalName != MailSchema.EmailServerProfile) return;
        var merged = new Record(row.LogicalName);
        if (stored is not null) foreach (var (name, value) in stored.Attributes) merged[name] = value;
        foreach (var (name, value) in row.Attributes) merged[name] = value;
        Validate(merged);
        foreach (var column in SettledColumns)
        {
            var settled = merged.GetValue<ChoiceValue>(column);
            if (settled is not null && settled.Value != stored?.GetValue<ChoiceValue>(column)?.Value)
                row[column] = new ChoiceValue(settled.Value);
        }
    }

    private static int? Value(Record e, string column) => e.GetValue<ChoiceValue>(column)?.Value;

    private static string Describe(Dictionary<int, string> labels, int value) =>
        labels.TryGetValue(value, out var label) ? $"{value} ({label})" : value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static XrmdFaultException Refused(string name, string reason) =>
        XrmdFaultException.InvalidArgument($"Email server profile '{name}': {reason}.");
}
