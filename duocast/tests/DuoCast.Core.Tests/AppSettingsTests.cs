using System;
using DuoCast;
using Xunit;

namespace DuoCast.Core.Tests;

public sealed class AppSettingsTests
{
    [Fact]
    public void SchemaVersionIsMigratedToCurrent()
    {
        var settings = new AppSettings { SchemaVersion = 0 };
        settings.Normalize();

        Assert.Equal(AppSettings.CurrentSchemaVersion, settings.SchemaVersion);
    }

    [Fact]
    public void StartWithWindowsDefaultsOffAndSurvivesNormalize()
    {
        var settings = new AppSettings();
        settings.Normalize();
        Assert.False(settings.StartWithWindows);

        settings.StartWithWindows = true;
        settings.Normalize();
        Assert.True(settings.StartWithWindows);
    }

    [Fact]
    public void DefaultsNormalizeToTwoChannelsAndFiftyMs()
    {
        var settings = new AppSettings();
        settings.Normalize();

        Assert.Equal(2, settings.ChannelCount);
        Assert.Equal(50, settings.BufferMs);
        Assert.Equal(2, settings.Channels.Count);
        Assert.Equal(78, settings.Channels[0].Volume);
        Assert.Equal(52, settings.Channels[1].Volume);
    }

    [Theory]
    [InlineData(30, 40)]
    [InlineData(50, 50)]
    [InlineData(70, 60)]
    [InlineData(100, 80)]
    [InlineData(500, 120)]
    public void BufferBucketsNormalize(int input, int expected)
    {
        var settings = new AppSettings();
        settings.BufferMs = input;
        settings.Normalize();

        Assert.Equal(expected, settings.BufferMs);
    }

    [Fact]
    public void ChannelCountIsClampedToSupportedRange()
    {
        var settings = new AppSettings();
        settings.ChannelCount = 0;
        settings.Normalize();
        Assert.Equal(2, settings.ChannelCount);

        settings.ChannelCount = 99;
        settings.Normalize();
        Assert.Equal(AudioLimits.MaxChannels, settings.ChannelCount);
    }

    [Fact]
    public void LegacyFieldsMigrateIntoChannelsAndDevices()
    {
        var settings = new AppSettings
        {
            VolumeA = 80,
            VolumeB = 40,
            DeviceAId = "device-a",
            DeviceBId = "device-b",
            OffsetA = 10,
            OffsetB = 20
        };

        settings.Normalize();

        Assert.Equal(2, settings.Channels.Count);
        Assert.Equal(80, settings.Channels[0].Volume);
        Assert.Equal(10, settings.Channels[0].DelayMs);
        Assert.Equal("device-a", settings.Channels[0].DeviceId);
        Assert.Equal(40, settings.Channels[1].Volume);
        Assert.Equal(20, settings.Channels[1].DelayMs);
        Assert.True(settings.Devices.ContainsKey("device-a"));
        Assert.True(settings.Devices.ContainsKey("device-b"));
        Assert.Null(settings.VolumeA);
        Assert.Null(settings.DeviceAId);
    }

    [Fact]
    public void EqBandsAreClampedAndNanBecomesZero()
    {
        var settings = new AppSettings();
        settings.Normalize();
        settings.Channels[0].Eq = new[] { 12.5f, -12.5f, float.NaN, 3f };

        settings.Normalize();

        Assert.Equal(12f, settings.Channels[0].Eq[0]);
        Assert.Equal(-12f, settings.Channels[0].Eq[1]);
        Assert.Equal(0f, settings.Channels[0].Eq[2]);
        Assert.Equal(3f, settings.Channels[0].Eq[3]);
    }

    [Fact]
    public void NormalizeBandsReturnsTenBandsForNull()
    {
        var bands = AppSettings.NormalizeBands(null);

        Assert.Equal(10, bands.Length);
        Assert.All(bands, value => Assert.Equal(0f, value));
    }

    [Fact]
    public void LegacyProcessNamesMigrateToAppKeys()
    {
        var settings = new AppSettings
        {
            TapScope = TapScope.Apps,
            TapProcessNames = { "chrome.exe" }
        };

        settings.Normalize();

        Assert.Equal(TapScope.Apps, settings.TapScope);
        Assert.Contains("chrome.exe", settings.TapAppKeys, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("chrome.exe", settings.TapAppNames, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppKeysAreTrimmedAndDeduplicated()
    {
        var settings = new AppSettings();
        settings.TapAppKeys.AddRange(new[] { " C:\\Apps\\Player.exe ", "c:\\apps\\player.exe", "  " });
        settings.TapAppNames.AddRange(new[] { " Player ", "player", " " });

        settings.Normalize();

        Assert.Single(settings.TapAppKeys);
        Assert.Single(settings.TapAppNames);
        Assert.Equal("C:\\Apps\\Player.exe", settings.TapAppKeys[0]);
        Assert.Equal("Player", settings.TapAppNames[0]);
    }

    [Fact]
    public void AppsScopeWithoutAnySelectionFallsBackToAll()
    {
        var settings = new AppSettings { TapScope = TapScope.Apps };
        settings.TapPids.Clear();
        settings.TapProcessNames.Clear();
        settings.TapAppKeys.Clear();
        settings.TapAppNames.Clear();

        settings.Normalize();

        Assert.Equal(TapScope.All, settings.TapScope);
    }

    [Fact]
    public void RelayRecoveryFieldsAreTrimmed()
    {
        var settings = new AppSettings
        {
            RelayDeviceId = "  relay-id  ",
            RelayPreviousDefaultId = "  previous-id  ",
            RelayPreviousDefaultName = "  Speakers  "
        };

        settings.Normalize();

        Assert.Equal("relay-id", settings.RelayDeviceId);
        Assert.Equal("previous-id", settings.RelayPreviousDefaultId);
        Assert.Equal("Speakers", settings.RelayPreviousDefaultName);
    }

    [Fact]
    public void ChannelCloneDoesNotShareEqArray()
    {
        var channel = new ChannelState { Eq = new[] { 1f, 2f } };

        var clone = channel.Clone();
        clone.Eq[0] = 99;

        Assert.Equal(1f, channel.Eq[0]);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 5)]
    [InlineData(10, 10)]
    [InlineData(30, 30)]
    [InlineData(7, 0)]
    [InlineData(-5, 0)]
    public void IdleStopMinutesOnlyKeepsSupportedBuckets(int input, int expected)
    {
        var settings = new AppSettings { IdleStopMinutes = input };
        settings.Normalize();

        Assert.Equal(expected, settings.IdleStopMinutes);
    }

    [Fact]
    public void EqProfilesAreTrimmedAndClamped()
    {
        var settings = new AppSettings();
        settings.EqProfiles["  Headphones  "] = new[] { 12.5f, -13f, float.NaN };
        settings.EqProfiles["Studio"] = new[] { 1f };
        settings.EqProfiles["   "] = new[] { 2f };

        settings.Normalize();

        Assert.Equal(2, settings.EqProfiles.Count);
        Assert.True(settings.EqProfiles.ContainsKey("Headphones"));

        var bands = settings.EqProfiles["Headphones"];
        Assert.Equal(10, bands.Length);
        Assert.Equal(12f, bands[0]);
        Assert.Equal(-12f, bands[1]);
        Assert.Equal(0f, bands[2]);
    }

    [Fact]
    public void DeviceProfileBindingIsClearedWhenProfileIsGone()
    {
        var settings = new AppSettings();
        settings.Devices["device-a"] = new DeviceSettings { EqProfile = "  Live Room  " };
        settings.Devices["device-b"] = new DeviceSettings { EqProfile = "Missing" };
        settings.EqProfiles["Live Room"] = new float[10];

        settings.Normalize();

        Assert.Equal("Live Room", settings.Devices["device-a"].EqProfile);
        Assert.Null(settings.Devices["device-b"].EqProfile);
    }

    [Fact]
    public void DeviceSettingsCloneCopiesProfileBinding()
    {
        var memory = new DeviceSettings { EqProfile = "Headphones" };

        var clone = memory.Clone();

        Assert.Equal("Headphones", clone.EqProfile);
    }

    [Fact]
    public void MutedIsNotSerialized()
    {
        var settings = new AppSettings();
        settings.Normalize();
        settings.Channels[0].Muted = true;

        var json = System.Text.Json.JsonSerializer.Serialize(settings.Channels[0]);

        Assert.DoesNotContain("Muted", json, StringComparison.Ordinal);
    }

    [Fact]
    public void GrowingChannelCountKeepsExistingSlotsAndAddsDefaults()
    {
        var settings = new AppSettings { ChannelCount = 3 };
        settings.Channels.Add(new ChannelState { Volume = 90 });
        settings.Channels.Add(new ChannelState { Volume = 33 });

        settings.Normalize();

        Assert.Equal(3, settings.Channels.Count);
        Assert.Equal(90, settings.Channels[0].Volume);
        Assert.Equal(33, settings.Channels[1].Volume);
        Assert.Equal(52, settings.Channels[2].Volume);
    }

    [Fact]
    public void ShrinkingChannelCountTruncatesExtraSlots()
    {
        var settings = new AppSettings { ChannelCount = 1 };
        settings.Channels.Add(new ChannelState { Volume = 90 });
        settings.Channels.Add(new ChannelState { Volume = 33 });
        settings.Channels.Add(new ChannelState { Volume = 44 });

        settings.Normalize();

        Assert.Single(settings.Channels);
        Assert.Equal(90, settings.Channels[0].Volume);
    }

    [Theory]
    [InlineData(31, 40)]
    [InlineData(35, 40)]
    [InlineData(36, 40)]
    [InlineData(40, 40)]
    [InlineData(45, 40)]
    [InlineData(46, 50)]
    [InlineData(50, 50)]
    [InlineData(55, 50)]
    [InlineData(56, 60)]
    [InlineData(60, 60)]
    [InlineData(61, 60)]
    [InlineData(70, 60)]
    [InlineData(71, 80)]
    [InlineData(100, 80)]
    [InlineData(101, 120)]
    public void BufferBucketEdgesNormalizeToNearestOption(int input, int expected)
    {
        var settings = new AppSettings { BufferMs = input };
        settings.Normalize();

        Assert.Equal(expected, settings.BufferMs);
    }

    [Fact]
    public void DeviceValuesAreClampedAndNaNSafe()
    {
        var settings = new AppSettings();
        settings.Devices["nan"] = new DeviceSettings { Volume = double.NaN, DelayMs = 999 };
        settings.Devices["loud"] = new DeviceSettings { Volume = 130, DelayMs = -5 };

        settings.Normalize();

        Assert.Equal(52, settings.Devices["nan"].Volume);
        Assert.Equal(300, settings.Devices["nan"].DelayMs);
        Assert.Equal(120, settings.Devices["loud"].Volume);
        Assert.Equal(0, settings.Devices["loud"].DelayMs);
    }

    [Fact]
    public void InvalidTapScopeFallsBackToAll()
    {
        var settings = new AppSettings { TapScope = (TapScope)42 };
        settings.Normalize();

        Assert.Equal(TapScope.All, settings.TapScope);
    }

    [Fact]
    public void WhitespaceRelayFieldsBecomeNull()
    {
        var settings = new AppSettings
        {
            RelayDeviceId = "   ",
            RelayPreviousDefaultId = "\t",
            RelayPreviousDefaultName = " "
        };

        settings.Normalize();

        Assert.Null(settings.RelayDeviceId);
        Assert.Null(settings.RelayPreviousDefaultId);
        Assert.Null(settings.RelayPreviousDefaultName);
    }

    [Fact]
    public void EqProfileNamesAreTruncatedToTwentyFourChars()
    {
        var settings = new AppSettings();
        settings.EqProfiles[new string('x', 30)] = new float[10];

        settings.Normalize();

        var name = Assert.Single(settings.EqProfiles.Keys);
        Assert.Equal(24, name.Length);
    }

    [Fact]
    public void EqProfileCountIsCappedAtTwentyFour()
    {
        var settings = new AppSettings();
        for (var i = 0; i < 30; i++)
        {
            settings.EqProfiles["p" + i.ToString("00")] = new float[10];
        }

        settings.Normalize();

        Assert.Equal(24, settings.EqProfiles.Count);
    }

    [Fact]
    public void EqProfileNamesAreCaseInsensitive()
    {
        var settings = new AppSettings();
        settings.EqProfiles["Studio"] = new[] { 1f };
        settings.EqProfiles["studio"] = new[] { 2f };

        settings.Normalize();

        var pair = Assert.Single(settings.EqProfiles);
        Assert.Equal(2f, pair.Value[0]);
    }

    [Fact]
    public void LegacyMigrationDoesNotOverwriteExistingChannels()
    {
        var settings = new AppSettings { VolumeA = 10, DeviceAId = "legacy-device" };
        settings.Channels.Add(new ChannelState { Volume = 99 });

        settings.Normalize();

        Assert.Equal(2, settings.Channels.Count);
        Assert.Equal(99, settings.Channels[0].Volume);
        Assert.Equal(10, settings.Devices["legacy-device"].Volume);
    }

    [Fact]
    public void NaNChannelVolumeFallsBackToSlotDefault()
    {
        var settings = new AppSettings();
        settings.Channels.Add(new ChannelState { Volume = double.NaN });
        settings.Channels.Add(new ChannelState { Volume = double.NaN });

        settings.Normalize();

        Assert.Equal(78, settings.Channels[0].Volume);
        Assert.Equal(52, settings.Channels[1].Volume);
    }

    [Fact]
    public void ChannelDelayIsClamped()
    {
        var settings = new AppSettings();
        settings.Channels.Add(new ChannelState { DelayMs = -10 });
        settings.Channels.Add(new ChannelState { DelayMs = 5000 });

        settings.Normalize();

        Assert.Equal(0, settings.Channels[0].DelayMs);
        Assert.Equal(300, settings.Channels[1].DelayMs);
    }

    [Fact]
    public void EmptyHotKeyLabelRestoresDefaultChord()
    {
        var settings = new AppSettings
        {
            HotKeyLabel = "   ",
            HotKeyModifiers = 0,
            HotKeyKey = 0
        };

        settings.Normalize();

        Assert.Equal(HotKeyDefaults.DefaultLabel, settings.HotKeyLabel);
        Assert.Equal(HotKeyDefaults.DefaultModifiers, settings.HotKeyModifiers);
        Assert.Equal(HotKeyDefaults.DefaultKey, settings.HotKeyKey);
    }

    [Fact]
    public void NullDeviceEntryIsRemoved()
    {
        var settings = new AppSettings();
        settings.Devices["ghost"] = null!;

        settings.Normalize();

        Assert.False(settings.Devices.ContainsKey("ghost"));
    }

    [Fact]
    public void OptionalRuntimeFieldsSurviveNormalize()
    {
        var settings = new AppSettings
        {
            MuteOriginal = true,
            CaptureDeviceId = "capture-1",
            LastFile = @"C:\media\movie.mkv"
        };

        settings.Normalize();

        Assert.True(settings.MuteOriginal);
        Assert.Equal("capture-1", settings.CaptureDeviceId);
        Assert.Equal(@"C:\media\movie.mkv", settings.LastFile);
    }

    [Fact]
    public void NullChannelEntryIsReplacedWithDefault()
    {
        var settings = new AppSettings { ChannelCount = 2 };
        settings.Channels.Add(null!);
        settings.Channels.Add(new ChannelState { Volume = 40 });

        settings.Normalize();

        Assert.Equal(2, settings.Channels.Count);
        Assert.NotNull(settings.Channels[0]);
        Assert.Equal(78, settings.Channels[0].Volume);
        Assert.Equal(40, settings.Channels[1].Volume);
    }

    [Fact]
    public void NullCollectionsInJsonAreRebuilt()
    {
        const string json = """
            {
              "schemaVersion": 0,
              "channelCount": 3,
              "channels": null,
              "devices": null,
              "eqProfiles": null,
              "tapAppKeys": null,
              "tapAppNames": null,
              "tapPids": null,
              "tapProcessNames": null
            }
            """;

        var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        settings.Normalize();

        Assert.Equal(3, settings.ChannelCount);
        Assert.Equal(3, settings.Channels.Count);
        Assert.Empty(settings.Devices);
        Assert.Empty(settings.EqProfiles);
        Assert.Empty(settings.TapAppKeys);
    }
}
