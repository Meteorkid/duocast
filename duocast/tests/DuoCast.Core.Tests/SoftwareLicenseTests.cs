using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuoCast.Licensing;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Xunit;

namespace DuoCast.Core.Tests;

public class SoftwareLicenseTests
{
    private const string DeviceA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string DeviceB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    // 真实生产 API 于 2026-12-27 签发的 trial 租约（探测设备；只含签名租约与 deviceId，不含设备令牌）。
    private const string RealTrialDeviceId = "ca1df55819f88ed35964e73c4fd2d3a3f58055861a5d7d67d651b44320a1a5f5";
    private const string RealTrialLease =
        "MSL1.eyJ2ZXJzaW9uIjoxLCJwcm9kdWN0SWQiOiJkdW9jYXN0IiwiZGV2aWNlSWQiOiJjYTFkZjU1ODE5Zjg4ZWQzNTk2NGU3M2M0ZmQyZDNhM2Y1ODA1NTg2MWE1ZDdkNjdkNjUxYjQ0MzIwYTFhNWY1IiwibGljZW5zZUlkIjoiMmYwMjcxNGYtNDlhZi00NTIxLTg2ODMtMThiOWI1MTJkYzdkIiwia2luZCI6InRyaWFsIiwiaXNzdWVkQXQiOjE3OTgzNTA4MDQsImV4cGlyZXNBdCI6MTc5ODk1NTYwNCwiZW50aXRsZW1lbnRFeHBpcmVzQXQiOjE3OTg5NTU2MDR9.wInw0g7nz_3FyIqSu45shebQvwJZvevqBu0Pb6FoCkRaoujI8lflVt9lk3kuU2yFHK1BLyrDf5Nqu5sUZgvmCw";

    private static readonly byte[] TestSeed = Repeat(7, 32);
    private static readonly byte[] OtherSeed = Repeat(9, 32);

    private static readonly double BaseTime = 1_800_000_000;

    // ── MSL1 验签与字段规则 ────────────────────────────────────

    [Fact]
    public void VerifyLease_AcceptsRealProductionLeaseWithEmbeddedPublicKey()
    {
        var key = SoftwareLicense.ResolvePublicKey();
        Assert.NotNull(key);
        Assert.Equal("feea02bdbb70c8aad874eb326b3ba601f825a3ceaf039254aaa1091288ca424e", SoftwareLicense.PublicKeyFingerprint(key!));

        var payload = SoftwareLicense.VerifyLease(RealTrialLease, key!, RealTrialDeviceId);
        Assert.Equal(1, payload.Version);
        Assert.Equal("duocast", payload.ProductId);
        Assert.Equal(RealTrialDeviceId, payload.DeviceId);
        Assert.Equal("trial", payload.Kind);
        Assert.Equal(1798350804d, payload.IssuedAt);
        Assert.Equal(1798955604d, payload.ExpiresAt);
        Assert.Equal(1798955604d, payload.EntitlementExpiresAt);
        Assert.True(payload.IsTrial);
    }

    [Fact]
    public void VerifyLease_RejectsBindingMismatchTamperingAndWrongKey()
    {
        var now = BaseTime;
        var lease = MakeLease("duocast", DeviceA, "trial", (long)now, (long)now + 86400, now + 7 * 86400);
        var pub = PublicKeyOf(TestSeed);

        var payload = SoftwareLicense.VerifyLease(lease, pub, DeviceA);
        Assert.Equal("trial", payload.Kind);

        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(lease, pub, DeviceB));
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(lease, PublicKeyOf(OtherSeed), DeviceA));

        var wrongProduct = MakeLease("xisland", DeviceA, "trial", (long)now, (long)now + 86400, now + 7 * 86400);
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(wrongProduct, pub, DeviceA));

        var parts = lease.Split('.');
        var tampered = $"MSL1.{Base64Url(Encoding.UTF8.GetBytes("{\"version\":1}"))}.{parts[2]}";
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(tampered, pub, DeviceA));

        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease("XNK1-old-code", pub, DeviceA));
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease("MSL1.a.b.c", pub, DeviceA));
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(string.Empty, pub, DeviceA));
    }

    [Fact]
    public void VerifyLease_EnforcesOfflineEntitlementAndKindLimits()
    {
        var now = BaseTime;
        var pub = PublicKeyOf(TestSeed);

        var lifetime = MakeLease("duocast", DeviceA, "lifetime", (long)now, (long)now + 7 * 86400, null);
        Assert.Equal("lifetime", SoftwareLicense.VerifyLease(lifetime, pub, DeviceA).Kind);
        Assert.Null(SoftwareLicense.VerifyLease(lifetime, pub, DeviceA).EntitlementExpiresAt);

        // 租约超过 7 天离线上限
        var tooLong = MakeLease("duocast", DeviceA, "lifetime", (long)now, (long)now + 7 * 86400 + 1, null);
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(tooLong, pub, DeviceA));

        // 永久授权不应有使用权截止时间
        var lifetimeWithEnd = MakeLease("duocast", DeviceA, "lifetime", (long)now, (long)now + 86400, now + 86400);
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(lifetimeWithEnd, pub, DeviceA));

        // 租约不得超过使用权期限
        var overEntitlement = MakeLease("duocast", DeviceA, "monthly", (long)now, (long)now + 10, now + 9);
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(overEntitlement, pub, DeviceA));

        // 试用使用权不得超过签发时刻 7 天
        var trialTooLong = MakeLease("duocast", DeviceA, "trial", (long)now, (long)now + 10, now + 7 * 86400 + 1);
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(trialTooLong, pub, DeviceA));

        // 试用缺使用权截止时间
        var trialNoEnd = MakeLease("duocast", DeviceA, "trial", (long)now, (long)now + 10, null);
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(trialNoEnd, pub, DeviceA));

        // 未知授权类型
        var weekly = MakeLease("duocast", DeviceA, "weekly", (long)now, (long)now + 10, now + 20);
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(weekly, pub, DeviceA));

        // 到期不晚于签发
        var inverted = MakeLease("duocast", DeviceA, "monthly", (long)now, (long)now, now + 100);
        Assert.Throws<LicenseLeaseException>(() => SoftwareLicense.VerifyLease(inverted, pub, DeviceA));
    }

    // ── 会话状态机 ────────────────────────────────────────────

    [Fact]
    public async Task TrialStart_RequiresServerLease_NoLocalOfflineFallback()
    {
        var now = BaseTime;
        var store = new MemoryStore();
        var api = new StubApi();
        var session = NewSession(store, api, () => now);

        // 本地没有任何租约：即便时钟在本地"首次运行"7 天内也不放行（首次试用必须联网登记）。
        var before = session.Status;
        Assert.Equal(LicenseStateKind.NeedsConnection, before.State);
        Assert.False(before.Allowed);

        // 先模拟断网：仍未放行。
        api.TrialResult = NetworkError();
        var offline = await session.StartAsync();
        Assert.False(offline.Ok);
        Assert.Equal(LicenseStateKind.NeedsConnection, session.Status.State);
        Assert.False(session.Status.Allowed);

        // 联网后拿到签名租约。
        api.TrialResult = LeaseOk(MakeLease("duocast", DeviceA, "trial", (long)now, (long)now + 7 * 86400, now + 7 * 86400), "tok-trial");
        var started = await session.StartAsync();
        Assert.True(started.Ok);
        Assert.Equal(LicenseStateKind.Trial, session.Status.State);
        Assert.True(session.Status.Allowed);
        Assert.Equal(7, session.Status.DaysLeft);
        Assert.Equal("tok-trial", store.Record!.DeviceToken);
        Assert.Contains("剩余 7 天", session.Status.Message);
    }

    [Fact]
    public async Task ValidLease_AllowsOffline_ThenExpiresAtDeadline()
    {
        var now = BaseTime;
        var store = new MemoryStore
        {
            Record = new LicenseRecord
            {
                Lease = MakeLease("duocast", DeviceA, "monthly", (long)now, (long)now + 2 * 86400, now + 30 * 86400),
                DeviceToken = "tok",
                LastSeen = now
            }
        };
        var api = new StubApi { RefreshResult = NetworkError() };
        var session = NewSession(store, api, () => now);

        Assert.Equal(LicenseStateKind.Paid, session.Status.State);
        Assert.True(session.Status.Allowed);
        Assert.Contains("已激活", session.Status.Message);

        // 离线期间租约到期 → 过期锁定，不给额外宽限（离线期已经包含在 7 天租约里）。
        now += 2 * 86400 + 1;
        var expired = session.RefreshStatus();
        Assert.Equal(LicenseStateKind.Expired, expired.State);
        Assert.False(expired.Allowed);

        // 联网刷新成功 → 恢复放行。
        api.RefreshResult = LeaseOk(MakeLease("duocast", DeviceA, "monthly", (long)now, (long)now + 7 * 86400, now + 30 * 86400), "tok");
        var refreshed = await session.RefreshAsync();
        Assert.True(refreshed.Ok);
        Assert.Equal(LicenseStateKind.Paid, session.Status.State);
        Assert.True(session.Status.Allowed);
    }

    [Fact]
    public async Task NetworkErrorOnRefresh_KeepsValidLease_AndDoesNotExtendDeadline()
    {
        var now = BaseTime;
        var deadline = now + 1000;
        var store = new MemoryStore
        {
            Record = new LicenseRecord
            {
                Lease = MakeLease("duocast", DeviceA, "lifetime", (long)now, (long)deadline, null),
                DeviceToken = "tok",
                LastSeen = now
            }
        };
        var api = new StubApi { RefreshResult = NetworkError() };
        var session = NewSession(store, api, () => now);

        var result = await session.StartAsync();
        Assert.False(result.Ok);
        Assert.True(session.Status.Allowed);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds((long)deadline), session.Status.Deadline);

        now = deadline + 1;
        var after = session.RefreshStatus();
        Assert.Equal(LicenseStateKind.Expired, after.State);
        Assert.False(after.Allowed);
    }

    [Fact]
    public void ClockRollback_DoesNotReviveExpiredLease()
    {
        var now = BaseTime;
        var store = new MemoryStore
        {
            Record = new LicenseRecord
            {
                Lease = MakeLease("duocast", DeviceA, "lifetime", (long)now, (long)now + 100, null),
                DeviceToken = "tok",
                LastSeen = now
            }
        };
        var api = new StubApi();
        var session = NewSession(store, api, () => now);

        now += 500;
        Assert.Equal(LicenseStateKind.Expired, session.RefreshStatus().State);

        // 把系统时间拨回到租约有效期内：已保存的最近观测时间仍把有效期钉在过期之后。
        now = BaseTime + 10;
        Assert.Equal(LicenseStateKind.Expired, session.RefreshStatus().State);
    }

    [Fact]
    public async Task RefreshServerReject_BlocksAndPersistsAcrossRestart()
    {
        var now = BaseTime;
        var store = new MemoryStore
        {
            Record = new LicenseRecord
            {
                Lease = MakeLease("duocast", DeviceA, "lifetime", (long)now, (long)now + 7 * 86400, null),
                DeviceToken = "tok",
                LastSeen = now
            }
        };
        var api = new StubApi
        {
            RefreshResult = new LicenseCallResult(
                false, 403, null, null, "device_revoked",
                SoftwareLicense.DescribeError(403, "device_revoked", "设备授权已失效，请重新激活"), false)
        };
        var session = NewSession(store, api, () => now);

        var result = await session.StartAsync();
        Assert.False(result.Ok);
        Assert.Equal(LicenseStateKind.Invalid, session.Status.State);
        Assert.False(session.Status.Allowed);
        Assert.Contains("撤销", session.Status.Message);
        Assert.True(store.Record!.ServerBlocked);

        // 重启（重新读盘）：即使租约时间还没到且服务器网络正常，也不能再放行。
        api.RefreshResult = NetworkError();
        var restarted = NewSession(store, api, () => now);
        Assert.Equal(LicenseStateKind.Invalid, restarted.Status.State);
        Assert.False(restarted.Status.Allowed);
    }

    [Fact]
    public async Task Activate_StoresLeaseAndToken_ThenDeactivateRequiresServerConfirmation()
    {
        var now = BaseTime;
        var store = new MemoryStore();
        var api = new StubApi();
        var session = NewSession(store, api, () => now);
        Assert.False(session.Status.Allowed);

        // 激活码无效：提示文案，且不放行、不落盘。
        api.ActivateResult = new LicenseCallResult(
            false, 403, null, null, "invalid_code",
            SoftwareLicense.DescribeError(403, "invalid_code", "激活码无效或不适用于此软件"), false);
        var invalid = await session.ActivateAsync("WRONG-CODE-123456");
        Assert.False(invalid.Ok);
        Assert.Contains("激活码无效", invalid.Message);
        Assert.False(session.Status.Allowed);
        Assert.True(string.IsNullOrEmpty(store.Record?.Lease));
        Assert.Null(store.Record?.DeviceToken);

        // 正确激活码：拿到签名租约，落盘。
        api.ActivateResult = LeaseOk(MakeLease("duocast", DeviceA, "lifetime", (long)now, (long)now + 7 * 86400, null), "tok-paid");
        var ok = await session.ActivateAsync("  GOOD-CODE-123456  ");
        Assert.True(ok.Ok);
        Assert.Equal(LicenseStateKind.Paid, session.Status.State);
        Assert.True(session.Status.Allowed);
        Assert.Contains("永久", session.Status.Message);
        Assert.Equal("GOOD-CODE-123456", api.LastCode);
        Assert.Equal("tok-paid", store.Record!.DeviceToken);

        // 解绑需要联网确认：网络失败时不能伪造成功，租约保留。
        api.DeactivateResult = NetworkError();
        var offline = await session.DeactivateAsync();
        Assert.False(offline.Ok);
        Assert.True(session.Status.Allowed);
        Assert.Equal("tok-paid", store.Record!.DeviceToken);

        // 联网解绑成功：清除租约与令牌并持久化阻止状态，防止自动重新领试用。
        api.DeactivateResult = new LicenseCallResult(true, 200, null, null, null, "本机已解绑，激活名额已释放。", false);
        var deactivated = await session.DeactivateAsync();
        Assert.True(deactivated.Ok);
        Assert.False(session.Status.Allowed);
        Assert.Null(store.Record!.Lease);
        Assert.Null(store.Record!.DeviceToken);
        Assert.True(store.Record!.ServerBlocked);
        Assert.Contains("解绑", session.Status.Message);

        // 重启后仍要求重新激活，不会因为没租约就重新发试用。
        var restarted = NewSession(store, api, () => now);
        Assert.False(restarted.Status.Allowed);
        Assert.Equal(LicenseStateKind.Invalid, restarted.Status.State);
    }

    [Fact]
    public async Task Accept_RejectsLeaseWhenLocalClockFarFromIssuer()
    {
        var localNow = BaseTime;
        var issued = BaseTime + 600; // 超出 5 分钟容差
        var store = new MemoryStore();
        var api = new StubApi
        {
            ActivateResult = LeaseOk(MakeLease("duocast", DeviceA, "lifetime", (long)issued, (long)issued + 7 * 86400, null), "tok")
        };
        var session = NewSession(store, api, () => localNow);

        var result = await session.ActivateAsync("GOOD-CODE-123456");
        Assert.False(result.Ok);
        Assert.Contains("校准系统时间", result.Message);
        Assert.False(session.Status.Allowed);
        Assert.True(string.IsNullOrEmpty(store.Record?.Lease));
        Assert.Null(store.Record?.DeviceToken);
    }

    [Fact]
    public void StorageLoadFailure_BlocksUntilReloadWorks_AndSaveFailureBlocks()
    {
        var now = BaseTime;
        var lease = MakeLease("duocast", DeviceA, "lifetime", (long)now, (long)now + 7 * 86400, null);
        var store = new MemoryStore { LoadError = "授权状态格式无效。" };
        var api = new StubApi();
        var session = NewSession(store, api, () => now);
        Assert.False(session.Status.Allowed);
        Assert.Equal(LicenseStateKind.Invalid, session.Status.State);

        // 读盘恢复后重新验签 → 放行。
        store.LoadError = null;
        store.Record = new LicenseRecord { Lease = lease, DeviceToken = "tok", LastSeen = now };
        var recovered = session.RefreshStatus();
        Assert.Equal(LicenseStateKind.Paid, recovered.State);
        Assert.True(recovered.Allowed);

        // 写盘失败 → 阻止放行，哪怕租约还在有效期内。
        store.SaveError = "授权状态保存失败：磁盘只读";
        var blocked = session.RefreshStatus();
        Assert.False(blocked.Allowed);
        Assert.Equal(LicenseStateKind.Invalid, blocked.State);

        // 写盘恢复后重新放行。
        store.SaveError = null;
        var restored = session.RefreshStatus();
        Assert.True(restored.Allowed);
    }

    [Fact]
    public void UnconfiguredPublicKey_DoesNotLock()
    {
        var store = new MemoryStore();
        var api = new StubApi();
        var session = new LicenseSession(store, api, DeviceA, "PC", publicKey: null, nowSeconds: () => BaseTime);
        var status = session.RefreshStatus();
        Assert.Equal(LicenseStateKind.Unconfigured, status.State);
        Assert.True(status.Allowed);
        Assert.False(status.Enforcement);
        Assert.Contains("未配置授权公钥", status.Message);
    }

    // ── 错误文案 / 配置解析 / 设备身份 ──────────────────────────

    [Fact]
    public void DescribeError_TranslatesBusinessCodes()
    {
        Assert.Contains("激活码无效", SoftwareLicense.DescribeError(403, "invalid_code", null));
        Assert.Contains("3 台", SoftwareLicense.DescribeError(409, "device_limit", null));
        Assert.Contains("已激活", SoftwareLicense.DescribeError(409, "already_activated", null));
        Assert.Contains("撤销", SoftwareLicense.DescribeError(403, "device_revoked", "设备授权已失效，请重新激活"));
        Assert.Contains("到期", SoftwareLicense.DescribeError(403, "expired", null));
        Assert.Contains("试用已结束", SoftwareLicense.DescribeError(403, "invalid_trial", null));
        Assert.Contains("已撤销", SoftwareLicense.DescribeError(403, "revoked", null));
        Assert.Equal("服务端自定义中文错误", SoftwareLicense.DescribeError(409, "something_new", "服务端自定义中文错误"));
        Assert.Contains("暂不可用", SoftwareLicense.DescribeError(503, null, "Service Unavailable"));
        Assert.Contains("暂不可用", SoftwareLicense.DescribeError(500, "unavailable", null));
    }

    [Fact]
    public void ResolvePublicKey_AndBaseUrl()
    {
        var key = SoftwareLicense.ResolvePublicKey();
        Assert.NotNull(key);
        Assert.Equal(32, key!.Length);

        var testKey = PublicKeyOf(TestSeed);
        Assert.Equal(testKey, SoftwareLicense.ResolvePublicKey(Convert.ToBase64String(testKey)));
        Assert.Null(SoftwareLicense.ResolvePublicKey("not-base64!!"));
        Assert.Null(SoftwareLicense.ResolvePublicKey(Convert.ToBase64String(new byte[32])));

        Assert.Equal("https://www.imagentx.top", SoftwareLicense.ResolveBaseUrl());
        Assert.Equal("https://license.example", SoftwareLicense.ResolveBaseUrl("https://license.example/"));
        Assert.Equal("https://license.example", SoftwareLicense.ResolveBaseUrl("  https://license.example/  "));
    }

    [Fact]
    public void DeviceIdentity_IsLowercaseHexSha256_AndStable()
    {
        var id = DeviceIdentity.GetDeviceId(Path.Combine(Path.GetTempPath(), "duocast-test-" + Guid.NewGuid().ToString("N")));
        if (OperatingSystem.IsWindows())
        {
            Assert.Matches("^[a-f0-9]{64}$", id);
            var again = DeviceIdentity.GetDeviceId();
            Assert.Equal(id, again);
        }

        Assert.Matches("^[a-f0-9]{64}$", DeviceIdentity.HashHex("abc"));
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            DeviceIdentity.HashHex("abc"));
    }

    // ── HTTP 客户端契约 ────────────────────────────────────────

    [Fact]
    public async Task Client_PostsContractBody_AndParsesLeaseResponse()
    {
        var lease = MakeLease("duocast", DeviceA, "trial", (long)BaseTime, (long)BaseTime + 7 * 86400, BaseTime + 7 * 86400);
        var handler = new StubHandler((_, _) => Json(HttpStatusCode.OK,
            JsonSerializer.Serialize(new Dictionary<string, string> { ["lease"] = lease, ["deviceToken"] = "tok-123" })));
        var client = new SoftwareLicenseClient(handler, "https://license.example/");

        var trial = await client.TrialAsync(DeviceA, "PC-1");
        Assert.True(trial.Ok);
        Assert.Equal(lease, trial.Lease);
        Assert.Equal("tok-123", trial.DeviceToken);
        Assert.Equal("https://license.example/api/software-licenses/trial", handler.LastRequest!.RequestUri!.ToString());
        using (var doc = JsonDocument.Parse(handler.LastBody!))
        {
            var root = doc.RootElement;
            Assert.Equal("duocast", root.GetProperty("productId").GetString());
            Assert.Equal(DeviceA, root.GetProperty("deviceId").GetString());
            Assert.Equal("PC-1", root.GetProperty("deviceName").GetString());
            Assert.False(root.TryGetProperty("code", out _));
            Assert.False(root.TryGetProperty("deviceToken", out _));
        }

        var activate = await client.ActivateAsync(DeviceA, "PC-1", "  CODE-123456  ");
        Assert.True(activate.Ok);
        Assert.EndsWith("/api/software-licenses/activate", handler.LastRequest!.RequestUri!.ToString());
        Assert.Contains("\"code\":\"CODE-123456\"", handler.LastBody);

        var refresh = await client.RefreshAsync(DeviceA, "PC-1", "tok-123");
        Assert.True(refresh.Ok);
        Assert.EndsWith("/api/software-licenses/refresh", handler.LastRequest!.RequestUri!.ToString());
        Assert.Contains("\"deviceToken\":\"tok-123\"", handler.LastBody);

        handler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.NoContent);
        var deactivate = await client.DeactivateAsync(DeviceA, "PC-1", "tok-123");
        Assert.True(deactivate.Ok);
        Assert.EndsWith("/api/software-licenses/deactivate", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Client_MapsServerErrors_RejectsBadResponsesAndInsecureBase()
    {
        var handler = new StubHandler((_, _) => Json(HttpStatusCode.Conflict,
            "{\"error\":\"已达到 3 台设备上限，请到网站解绑旧设备\",\"code\":\"device_limit\"}"));
        var client = new SoftwareLicenseClient(handler, "https://license.example");

        var limit = await client.ActivateAsync(DeviceA, "PC-1", "CODE-123456");
        Assert.False(limit.Ok);
        Assert.Equal("device_limit", limit.ErrorCode);
        Assert.False(limit.NetworkError);
        Assert.Contains("3 台", limit.Message);

        handler.Responder = (_, _) => Json(HttpStatusCode.BadRequest, "{\"error\":\"请求参数无效\",\"code\":\"invalid_request\"}");
        var bad = await client.TrialAsync(DeviceA, "PC-1");
        Assert.False(bad.Ok);
        Assert.False(bad.NetworkError);
        Assert.Contains("请求参数无效", bad.Message);

        handler.Responder = (_, _) => Json(HttpStatusCode.OK, "{\"unexpected\":true}");
        var junk = await client.TrialAsync(DeviceA, "PC-1");
        Assert.False(junk.Ok);
        Assert.Contains("无法识别", junk.Message);

        handler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://evil.example/") }
        };
        var redirect = await client.TrialAsync(DeviceA, "PC-1");
        Assert.False(redirect.Ok);
        Assert.Contains("重定向", redirect.Message);

        handler.Responder = (_, _) => throw new HttpRequestException("offline");
        var network = await client.RefreshAsync(DeviceA, "PC-1", "tok");
        Assert.False(network.Ok);
        Assert.True(network.NetworkError);
        Assert.Contains("离线期限", network.Message);

        var insecure = await new SoftwareLicenseClient(handler, "http://license.example").TrialAsync(DeviceA, "PC-1");
        Assert.False(insecure.Ok);
        Assert.Contains("HTTPS", insecure.Message);
    }

    // ── 测试辅助 ───────────────────────────────────────────────

    private static LicenseSession NewSession(MemoryStore store, StubApi api, Func<double> clock) =>
        new(store, api, DeviceA, "TEST-PC", PublicKeyOf(TestSeed), clock);

    private static LicenseCallResult NetworkError() =>
        new(false, 0, null, null, null, "暂时无法连接授权服务；已有授权可在离线期限内继续使用。", true);

    private static LicenseCallResult LeaseOk(string lease, string token) =>
        new(true, 200, lease, token, null, "授权已更新。", false);

    private static byte[] PublicKeyOf(byte[] seed) =>
        new Ed25519PrivateKeyParameters(seed, 0).GeneratePublicKey().GetEncoded();

    private static string MakeLease(
        string productId,
        string deviceId,
        string kind,
        long issuedAt,
        long expiresAt,
        double? entitlementExpiresAt,
        byte[]? seed = null)
    {
        var entitlement = entitlementExpiresAt.HasValue
            ? ((long)entitlementExpiresAt.Value).ToString(CultureInfo.InvariantCulture)
            : "null";
        var payload =
            $"{{\"version\":1,\"productId\":\"{productId}\",\"deviceId\":\"{deviceId}\",\"licenseId\":\"lic-test\","
            + $"\"kind\":\"{kind}\",\"issuedAt\":{issuedAt.ToString(CultureInfo.InvariantCulture)},"
            + $"\"expiresAt\":{expiresAt.ToString(CultureInfo.InvariantCulture)},\"entitlementExpiresAt\":{entitlement}}}";
        var segment = Base64Url(Encoding.UTF8.GetBytes(payload));
        var message = Encoding.ASCII.GetBytes("MSL1." + segment);
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(seed ?? TestSeed, 0));
        signer.BlockUpdate(message, 0, message.Length);
        return $"MSL1.{segment}.{Base64Url(signer.GenerateSignature())}";
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static byte[] Repeat(byte value, int count)
    {
        var bytes = new byte[count];
        Array.Fill(bytes, value);
        return bytes;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class MemoryStore : ILicenseStore
    {
        public LicenseRecord? Record;
        public string? LoadError;
        public string? SaveError;
        public int Saves;

        public LicenseLoadResult Load()
        {
            if (LoadError != null)
            {
                return new LicenseLoadResult(null, LoadError);
            }

            if (Record == null)
            {
                return new LicenseLoadResult(null, null);
            }

            return new LicenseLoadResult(Clone(Record), null);
        }

        public string? Save(LicenseRecord record)
        {
            if (SaveError != null)
            {
                return SaveError;
            }

            Record = Clone(record);
            Saves++;
            return null;
        }

        private static LicenseRecord Clone(LicenseRecord record) => new()
        {
            Lease = record.Lease,
            DeviceToken = record.DeviceToken,
            LastSeen = record.LastSeen,
            ServerBlocked = record.ServerBlocked,
            ServerBlockedReason = record.ServerBlockedReason
        };
    }

    private sealed class StubApi : ILicenseApi
    {
        public LicenseCallResult TrialResult { get; set; } = NetworkError();
        public LicenseCallResult RefreshResult { get; set; } = NetworkError();
        public LicenseCallResult ActivateResult { get; set; } = NetworkError();
        public LicenseCallResult DeactivateResult { get; set; } = NetworkError();
        public string? LastCode { get; private set; }

        public Task<LicenseCallResult> TrialAsync(string deviceId, string deviceName, CancellationToken ct = default) =>
            Task.FromResult(TrialResult);

        public Task<LicenseCallResult> ActivateAsync(string deviceId, string deviceName, string code, CancellationToken ct = default)
        {
            LastCode = code;
            return Task.FromResult(ActivateResult);
        }

        public Task<LicenseCallResult> RefreshAsync(string deviceId, string deviceName, string deviceToken, CancellationToken ct = default) =>
            Task.FromResult(RefreshResult);

        public Task<LicenseCallResult> DeactivateAsync(string deviceId, string deviceName, string deviceToken, CancellationToken ct = default) =>
            Task.FromResult(DeactivateResult);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) => Responder = responder;

        public Func<HttpRequestMessage, string?, HttpResponseMessage> Responder { get; set; }
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return Responder(request, LastBody);
        }
    }
}