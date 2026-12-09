using Xrmd.Abstractions;
using Xrmd.Core.Secrets;

namespace Xrmd.Admin.Git.Hosts;

/// <summary>
/// Where the server gets the <see cref="IGitHostClient"/> of a binding: the one place that wraps <see cref="GitHostClientFactory"/>, and the seam
/// a test host replaces to run sessions against an in-memory host instead of the network.
/// </summary>
public interface IGitHostClientProvider
{
    IGitHostClient Create(GitBinding binding, IGitCredentialSource credential);
}

/// <summary>The production <see cref="IGitHostClientProvider"/>: the REST clients of <see cref="GitHostClientFactory"/>.</summary>
public sealed class GitHostClientProvider(GitHostClientFactory factory) : IGitHostClientProvider
{
    public IGitHostClient Create(GitBinding binding, IGitCredentialSource credential) => factory.Create(binding, credential);
}

/// <summary>
/// Builds the client of a binding from its stored credential: reads it, decrypts it with the installation key (purpose
/// <see cref="GitEndpoints.CredentialPurpose"/>, the organization id as associated data) and hands the clear value to the client's credential
/// source. The clear value lives in the source only; nothing here logs it.
/// </summary>
public sealed class GitHostConnector(GitBindingStore bindings, SecretProtectorHolder holder, IGitHostClientProvider provider)
{
    /// <exception cref="Xrmd.Core.Errors.XrmdFaultException">409 when the installation has no secrets key.</exception>
    /// <exception cref="GitHostAuthException">The binding has no credential, or it cannot be decrypted with the installation key.</exception>
    public async Task<IGitHostClient> CreateAsync(DataSession session, GitBinding binding, CancellationToken ct)
    {
        var protector = holder.Protector ?? throw GitEndpoints.Conflict(GitEndpoints.MissingKeyMessage);
        var credential = await bindings.GetCredentialAsync(session, binding.SolutionId, ct)
                         ?? throw new GitHostAuthException("The binding has no credential: set one with PUT /authoring/git/bindings/{solution}/credential.");
        var organization = await GitEndpoints.OrganizationIdAsync(session, ct);
        string plaintext;
        try
        {
            plaintext = protector.Unprotect(GitEndpoints.CredentialPurpose, organization, credential.ProtectedValue);
        }
        catch (SecretProtectionException)
        {
            throw new GitHostAuthException("The stored credential cannot be decrypted with the installation's secrets key: set the credential again.");
        }
        return provider.Create(binding, new StaticGitCredentialSource(GitHostCredential.FromPlaintext(credential.Kind, plaintext)));
    }
}
