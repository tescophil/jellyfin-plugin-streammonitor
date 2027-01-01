using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// The town and country of viewers who aren't at home, from api.country.is. Only used when it is turned on, as it sends their
/// address to that service; addresses of a home network and other private ones are never sent.
/// </summary>
public class RemotePlaces
{
    private const int Most = 1000;

    private static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    private static readonly TimeSpan KeepUnknown = TimeSpan.FromDays(1);
    private static readonly TimeSpan TryAgain = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _http;
    private readonly ILogger<RemotePlaces> _logger;
    private readonly ConcurrentDictionary<IPAddress, (string? Place, DateTime Until)> _known = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="RemotePlaces"/> class.</summary>
    public RemotePlaces(IHttpClientFactory http, ILogger<RemotePlaces> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>The place of an address as far as it is known. If it isn't, it is looked up in the background for the next time.</summary>
    /// <param name="address">The address, not one of the home network.</param>
    /// <returns>Such as "Hamburg, Germany", or null.</returns>
    public string? Of(IPAddress address)
    {
        if (!IsPublic(address))
        {
            return null;
        }

        if (_known.TryGetValue(address, out var k) && k.Until > DateTime.UtcNow)
        {
            return k.Place;
        }

        if (_known.Count >= Most)
        {
            foreach (var old in _known.Where(x => x.Value.Until <= DateTime.UtcNow).Select(x => x.Key).Concat(_known.Keys.Take(Most / 10)).ToList())
            {
                _known.TryRemove(old, out _);
            }
        }

        // Noted first, so it is asked once however often the page refreshes.
        _known[address] = (k.Place, DateTime.UtcNow + TryAgain);
        _ = Task.Run(() => LookUpAsync(address, k.Place));
        return k.Place;
    }

    /// <summary>Whether an address is one of the internet, which has a place.</summary>
    internal static bool IsPublic(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return false;
        }

        var b = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? !(b[0] is 0 or 10 or 127 or >= 224
                || (b[0] == 100 && (b[1] & 0xC0) == 64) // providers' shared addresses, and Tailscale
                || (b[0] == 169 && b[1] == 254) || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168))
            : (b[0] & 0xE0) == 0x20;
    }

    /// <summary>Reads the service's answer.</summary>
    /// <param name="json">Such as {"ip":"77.1.2.3","country":"DE","city":"Hamburg"}.</param>
    /// <returns>Such as "Hamburg, Germany", or null when it doesn't know.</returns>
    internal static string? Read(string json)
    {
        using var answer = JsonDocument.Parse(json);
        string? Text(string name) => answer.RootElement.ValueKind == JsonValueKind.Object && answer.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString()!.Trim() is { Length: > 0 and < 80 } text ? text : null;
        var country = Text("country") is { } code ? CountryName(code) : null;
        return string.Join(", ", new[] { Text("city"), country }.Where(x => x != null).Distinct()) is { Length: > 0 } place ? place : null;
    }

    private static string CountryName(string code)
    {
        // Shorter than RegionInfo's, for the two that are most often too long for the column.
        switch (code.ToUpperInvariant())
        {
            case "GB":
                return "UK";
            case "US":
                return "USA";
        }

        try
        {
            return new RegionInfo(code).EnglishName;
        }
        catch (ArgumentException)
        {
            return code;
        }
    }

    private async Task LookUpAsync(IPAddress address, string? before)
    {
        // One at a time: the service allows ten a second.
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var answer = await _http.CreateClient(NamedClient.Default).GetAsync(new Uri($"https://api.country.is/{address}?fields=city"), limit.Token).ConfigureAwait(false);
            if (answer.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
            {
                _known[address] = (null, DateTime.UtcNow + KeepUnknown);
                return;
            }

            answer.EnsureSuccessStatusCode();
            _known[address] = (Read(await answer.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false)), DateTime.UtcNow + Keep);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _known[address] = (before, DateTime.UtcNow + TryAgain);
            _logger.LogDebug(ex, "Could not look up where a remote viewer is; trying again in {Minutes} minutes", TryAgain.TotalMinutes);
            Activity.Add(ActivityKind.Warning, "Could not look up where a remote viewer is: " + ex.Message);
        }
        finally
        {
            _one.Release();
        }
    }
}
