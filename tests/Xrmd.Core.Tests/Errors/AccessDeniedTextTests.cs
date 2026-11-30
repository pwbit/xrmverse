using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Xrmd.Core.Errors;
using Xrmd.Model.Security;

namespace Xrmd.Core.Tests.Errors;

/// <summary>
/// S.2e4a, Task 1: the text of the access-denied fault of the <see cref="AccessMask"/> overload of
/// <see cref="XrmdFaultException.AccessDenied(Guid, AccessMask, string, Guid)"/>, pinned on today's code before the
/// <c>AccessRights</c> overload goes (Decision 8): the right is written as the SDK enum <see cref="AccessRights"/> writes it, for a
/// single right, a combination and bits no member names.
/// </summary>
public class AccessDeniedTextTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(65536)]
    [InlineData(262144)]
    [InlineData(524288)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(0x7FFFFFFF)]
    public void Text_is_the_sdk_enum_text(int v)
    {
        var user = new Guid("0a0a0a0a-0000-4000-8000-000000000001");
        var id = new Guid("0b0b0b0b-0000-4000-8000-000000000002");

        var fault = XrmdFaultException.AccessDenied(user, (AccessMask)v, "account", id);

        fault.ErrorCode.Should().Be(ErrorCodes.AccessDenied);
        fault.HttpStatus.Should().Be(403);
        fault.Message.Should().Be($"Principal user with id {user} does not have {(AccessRights)v} right(s) for record with id {id} of entity account.");
    }
}
