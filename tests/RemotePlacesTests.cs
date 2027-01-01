using System.Collections.Concurrent;
using System.Net;
using Jellyfin.Plugin.StreamMonitor.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamMonitor.Tests;

public class RemotePlacesTests
{
    [Theory]
    [InlineData("""{"ip":"77.1.2.3","country":"DE","city":"Hamburg"}""", "Hamburg, Germany")]
    [InlineData("""{"ip":"1.1.1.1","country":"GB","city":null}""", "UK")]
    [InlineData("""{"ip":"1.1.1.1","country":"SG","city":"Singapore"}""", "Singapore")]
    [InlineData("""{"ip":"1.1.1.1","country":null}""", null)]
    [InlineData("[]", null)]
    public void ReadsTheAnswer(string json, string? place) => Assert.Equal(place, RemotePlaces.Read(json));

    [Theory]
    [InlineData("81.2.69.142", true)]
    [InlineData("2a02:8010::1", true)]
    [InlineData("192.168.1.5", false)]
    [InlineData("172.20.0.3", false)]
    [InlineData("100.101.102.103", false)]
    [InlineData("fd7a:115c::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("127.0.0.1", false)]
    public async Task OnlyAddressesOfTheInternetAreSent(string address, bool sent)
    {
        var web = new Web(HttpStatusCode.OK, """{"country":"FR","city":"Lyon"}""");
        var places = new RemotePlaces(web, NullLogger<RemotePlaces>.Instance);
        var ip = IPAddress.Parse(address);
        Assert.Null(places.Of(ip)); // never waits
        for (var i = 0; i < 20 && places.Of(ip) == null; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(sent ? "Lyon, France" : null, places.Of(ip));
        Assert.Equal(sent ? [$"https://api.country.is/{(address.Contains(':', StringComparison.Ordinal) ? ip.ToString() : address)}?fields=city"] : [], web.Asked);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task AFailureIsNotAskedAgainOnEveryRefresh(HttpStatusCode status)
    {
        var web = new Web(status, "{}");
        var places = new RemotePlaces(web, NullLogger<RemotePlaces>.Instance);
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(places.Of(IPAddress.Parse("81.2.69.142")));
            await Task.Delay(20);
        }

        Assert.Single(web.Asked);
    }

    private sealed class Web(HttpStatusCode status, string body) : HttpMessageHandler, IHttpClientFactory
    {
        public ConcurrentQueue<string> Asked { get; } = new();

        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Enqueue(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
