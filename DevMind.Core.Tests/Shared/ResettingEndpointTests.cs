// File: ResettingEndpointTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Pins the helper's contract: a request to a ResettingEndpoint fails fast
// with the same HttpRequestException a refused connection produces, not a
// hang, not a success, and not a different exception type.

using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class ResettingEndpointTests
    {
        [Fact]
        public async Task Request_FailsFast_WithHttpRequestException()
        {
            using var endpoint = new ResettingEndpoint();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<HttpRequestException>(
                () => http.GetAsync(endpoint.BaseUrl + "/v1/models"));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1000,
                $"reset endpoint took {sw.ElapsedMilliseconds} ms (expected < 1000 ms)");
        }

        [Fact]
        public async Task SecondRequest_AlsoFailsFast()
        {
            using var endpoint = new ResettingEndpoint();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            for (int i = 0; i < 2; i++)
                await Assert.ThrowsAnyAsync<HttpRequestException>(
                    () => http.GetAsync(endpoint.BaseUrl + "/v1/models"));
        }
    }
}
