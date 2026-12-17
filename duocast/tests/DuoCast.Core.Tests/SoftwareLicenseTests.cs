using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DuoCast.Licensing;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class SoftwareLicenseTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TrialLeaseAllowsUntilExpiryThenLocks()
    {
        var state = new LicenseState
        {
            DeviceId = "d1",
            Lease = new LicenseLease { Kind = "trial", ExpiresAt = Now.AddDays(7) }
        };
        Assert.True(SoftwareLicense.Evaluate(state, Now, serverReachable: true).Allowed);
        var locked = SoftwareLicense.Evaluate(state, Now.AddDays(8), serverReachable: true);
        Assert.Equal(LicenseAccess.Locked, locked.Access);
        Assert.Contains("设置与数据都还在", locked.Message);
    }

    [Fact]
    public void OfflineGraceAllowsSevenDaysAfterExpiryOnlyWhenUnreachable()
    {
        var state = new LicenseState
        {
            DeviceId = "d1",
            Lease = new LicenseLease { Kind = "paid", ExpiresAt = Now }
        };
        Assert.Equal(LicenseAccess.OfflineGrace,
            SoftwareLicense.Evaluate(state, Now.AddDays(3), serverReachable: false).Access);
        Assert.Equal(LicenseAccess.Locked,
            SoftwareLicense.Evaluate(state, Now.AddDays(8), serverReachable: false).Access);
        Assert.Equal(LicenseAccess.Locked,
            SoftwareLicense.Evaluate(state, Now.AddDays(3), serverReachable: true).Access);
    }

    [Fact]
    public void LocalFirstRunGetsSevenDayTrialWithoutServerLease()
    {
        var state = new LicenseState { DeviceId = "d1", FirstSeenAt = Now };
        Assert.True(SoftwareLicense.Evaluate(state, Now.AddDays(6), serverReachable: false).Allowed);
        Assert.False(SoftwareLicense.Evaluate(state, Now.AddDays(7), serverReachable: false).Allowed);
    }

    [Fact]
    public void ParsesLeaseAndDeviceToken()
    {
        var ok = SoftwareLicense.TryParseResponse(
            """{"lease":{"productId":"duocast","kind":"paid","expiresAt":"2027-12-17T00:00:00Z","maxDevices":3,"deviceCount":1},"deviceToken":"tok"}""",
            out var lease, out var token);
        Assert.True(ok);
        Assert.Equal("tok", token);
        Assert.True(lease!.IsPaid);
        Assert.Equal(3, lease.MaxDevices);
    }

    [Fact]
    public void DeviceLimitErrorTellsUserToDeactivateOldDevice()
    {
        Assert.Contains("解绑", SoftwareLicense.DescribeError(409, """{"error":"device_limit"}"""));
        Assert.Contains("3", SoftwareLicense.DescribeError(409, "device_limit"));
    }

    [Fact]
    public async Task ActivatePostsContractBodyToConfiguredBaseUrl()
    {
        string? url = null;
        string? body = null;
        var handler = new StubHandler(async request =>
        {
            url = request.RequestUri!.ToString();
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"lease":{"kind":"paid","expiresAt":"2027-12-17T00:00:00Z"},"deviceToken":"tok"}""",
                    Encoding.UTF8, "application/json")
            };
        });
        var client = new SoftwareLicenseClient(new HttpClient(handler), "https://example.test/");
        var result = await client.ActivateAsync("dev-1", "My PC", " CODE-1 ");

        Assert.True(result.Ok);
        Assert.Equal("https://example.test/api/software-licenses/activate", url);
        Assert.Contains("\"productId\":\"duocast\"", body);
        Assert.Contains("\"deviceId\":\"dev-1\"", body);
        Assert.Contains("\"deviceName\":\"My PC\"", body);
        Assert.Contains("\"code\":\"CODE-1\"", body);
    }

    [Fact]
    public async Task RefreshAndDeactivateSendDeviceToken()
    {
        var bodies = new System.Collections.Generic.List<string>();
        var handler = new StubHandler(async request =>
        {
            bodies.Add(request.RequestUri!.AbsolutePath + " " + await request.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"lease":{"kind":"trial","expiresAt":"2026-12-24T00:00:00Z"},"deviceToken":"tok2"}""",
                    Encoding.UTF8, "application/json")
            };
        });
        var client = new SoftwareLicenseClient(new HttpClient(handler), "https://example.test");
        Assert.True((await client.RefreshAsync("dev-1", "PC", "tok")).Ok);
        Assert.True((await client.DeactivateAsync("dev-1", "PC", "tok")).Ok);
        Assert.Contains("/refresh", bodies[0]);
        Assert.Contains("\"deviceToken\":\"tok\"", bodies[0]);
        Assert.Contains("/deactivate", bodies[1]);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _send;

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) => _send = send;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => _send(request);
    }
}
