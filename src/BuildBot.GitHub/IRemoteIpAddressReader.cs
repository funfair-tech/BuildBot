using System.Net;
using Microsoft.AspNetCore.Http;

namespace BuildBot.GitHub;

public interface IRemoteIpAddressReader
{
    IPAddress? Get(HttpContext context);
}
