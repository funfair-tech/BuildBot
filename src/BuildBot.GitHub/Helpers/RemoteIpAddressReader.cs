using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace BuildBot.GitHub.Helpers;

public sealed class RemoteIpAddressReader : IRemoteIpAddressReader
{
    [SuppressMessage(
        category: "FunFair.CodeAnalysis",
        checkId: "FFS0026",
        Justification = "BuildBot takes no FunFair.Common.Web dependency; the address is only logged, never trusted."
    )]
    public IPAddress? Get(HttpContext context)
    {
        return context.Connection.RemoteIpAddress;
    }
}
