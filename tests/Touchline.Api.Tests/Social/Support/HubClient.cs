using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Touchline.Api.Tests.Social.Support;

/// <summary>Hub connections to the test server over a real WebSocket, with the token in the access_token query string.</summary>
public static class HubClient
{
    public static async Task<HubConnection> ConnectAsync(SocialApiFactory api, string token)
    {
        var server = api.Server;
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, $"hubs/live?access_token={Uri.EscapeDataString(token)}"), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (context, ct) => await server.CreateWebSocketClient().ConnectAsync(context.Uri, ct);
            })
            .Build();
        await connection.StartAsync();
        return connection;
    }

    /// <summary>The code in "An unexpected error occurred invoking 'X' on the server. HubException: code: explanation".</summary>
    public static string Code(HubException e) =>
        Regex.Match(e.Message, @"HubException: (\w+):") is { Success: true } m ? m.Groups[1].Value : e.Message;
}
