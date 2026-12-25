namespace Xrmd.Plugins;

/// <summary>The user an operation runs for and the organization it runs in.</summary>
/// <param name="UserId">The user the operation runs as.</param>
/// <param name="InitiatingUserId">The user who made the request that caused the operation.</param>
/// <param name="BusinessUnitId">The business unit of <paramref name="UserId"/>.</param>
/// <param name="OrganizationId">The id of the organization.</param>
/// <param name="OrganizationName">The unique name of the organization.</param>
public sealed record CallerInfo(Guid UserId, Guid InitiatingUserId, Guid BusinessUnitId, Guid OrganizationId, string OrganizationName);
