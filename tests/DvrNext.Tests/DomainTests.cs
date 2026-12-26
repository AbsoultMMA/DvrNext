using DvrNext.Core;

namespace DvrNext.Tests;

public class DomainTests
{
    private static DeviceDraft Draft() => new()
    {
        Name = "DVR", Address = "192.0.2.10", Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua,
        Channels = [new Channel(0, "Entrada"), new Channel(1, "Garagem")],
    };

    [Fact]
    public void Device_validation_matches_the_upstream_rules()
    {
        var draft = Draft();
        draft.Validate();
        draft.Name = "   ";
        Assert.Equal("Informe nome e usuário do equipamento.", Assert.Throws<DeviceValidationException>(() => draft.Validate()).Message);
        draft = Draft(); draft.Address = "rtsp://192.0.2.10/x";
        Assert.Contains("IP ou domínio", Assert.Throws<DeviceValidationException>(() => draft.Validate()).Message);
        draft = Draft(); draft.Address = "192.0.2.10 ";
        Assert.Throws<DeviceValidationException>(() => draft.Validate());
        draft = Draft(); draft.Port = 0;
        Assert.Equal("A porta deve estar entre 1 e 65535.", Assert.Throws<DeviceValidationException>(() => draft.Validate()).Message);
        draft = Draft(); draft.Port = 65536;
        Assert.Throws<DeviceValidationException>(() => draft.Validate());
        draft = Draft(); draft.Connection = ConnectionMode.P2p; draft.Address = "serial_invalido";
        Assert.Contains("Cloud/P2P", Assert.Throws<DeviceValidationException>(() => draft.Validate()).Message);
        draft = Draft(); draft.Connection = ConnectionMode.P2p; draft.Address = "abc123"; draft.Serial = null; draft.Validate();
        draft.Connection = ConnectionMode.Address; draft.Address = "dvr.local"; draft.Serial = "bad_serial";
        Assert.Contains("serial válido", Assert.Throws<DeviceValidationException>(() => draft.Validate()).Message);
        draft = Draft(); draft.Channels = [new Channel(0, "A"), new Channel(0, "B")];
        Assert.Equal("Cada canal precisa de nome e número único.", Assert.Throws<DeviceValidationException>(() => draft.Validate()).Message);
        draft = Draft(); draft.Channels = [new Channel(0, "  ")];
        Assert.Throws<DeviceValidationException>(() => draft.Validate());
    }

    [Fact]
    public void Serials_are_uppercased_without_changing_hosts()
    {
        var draft = Draft(); draft.Address = "Camera.Example.org"; draft.Serial = "test-SERIAL01"; draft.NormalizeSerials();
        Assert.Equal("Camera.Example.org", draft.Address);
        Assert.Equal("TEST-SERIAL01", draft.Serial);
        var serialOnly = Draft(); serialOnly.Connection = ConnectionMode.P2p; serialOnly.Address = "serial-abc"; serialOnly.Serial = null; serialOnly.NormalizeSerials();
        Assert.Equal("SERIAL-ABC", serialOnly.Address);
        var normalized = NewDevice.Create(Draft(), "pw");
        Assert.Equal("pw", normalized.Password);
    }

    [Fact]
    public void Stamp_validates_calendar_period_and_rtsp_format()
    {
        Assert.Throws<RecordingFormatException>(() => Stamp.Parse("2026-02-29 12:00:00"));
        Assert.Equal("2024-02-29 23:59:59", Stamp.Parse("2024-02-29 23:59:59").Value);
        Assert.Throws<RecordingFormatException>(() => Stamp.Parse("2026-10-26 24:00:00"));
        Assert.Equal("Use data AAAA-MM-DD e hora HH:MM:SS.", Assert.Throws<RecordingFormatException>(() => Stamp.Parse("26/10/2026 10:00:00")).Message);
        Assert.Equal("O horário final deve ser posterior ao inicial.", Assert.Throws<RecordingFormatException>(() => RecordingPeriod.Parse("2026-10-26 12:00:00", "2026-10-26 11:00:00")).Message);
        Assert.Equal("Pesquise um dia de cada vez.", Assert.Throws<RecordingFormatException>(() => RecordingPeriod.Parse("2026-10-26 12:00:00", "2026-10-27 11:00:00")).Message);
        var (start, _) = RecordingPeriod.Parse("2026-10-26 00:00:00", "2026-10-26 23:59:59");
        Assert.Equal("2026_10_26_01_01_01", start.AtSecond(3661).Rtsp());
        Assert.Equal(3661, start.AtSecond(3661).Second());
        Assert.Equal("2026-10-26 23:59:59", start.AtSecond(999999).Value);
        Assert.True(Stamp.Parse("2026-10-26 10:00:00") < Stamp.Parse("2026-10-26 10:00:01"));
    }

    [Fact]
    public void Layout_presets_cover_the_viewport_without_overlaps_or_gaps()
    {
        Assert.Equal(18, Layouts.Counts.Length);
        for (var preset = 0; preset < Layouts.Counts.Length; preset++)
        {
            var cells = Layouts.Rectangles(preset);
            Assert.Equal(Layouts.Counts[preset], cells.Count);
            Assert.InRange(Math.Abs(cells.Sum(c => c.Width * c.Height) - 1.0), 0, 0.0001);
            for (var i = 0; i < cells.Count; i++)
            {
                var a = cells[i];
                Assert.True(a.X >= 0 && a.Y >= 0 && a.Width > 0 && a.Height > 0);
                Assert.True(a.X + a.Width <= 1.0001 && a.Y + a.Height <= 1.0001);
                foreach (var b in cells.Skip(i + 1))
                {
                    var width = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
                    var height = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
                    Assert.True(width < 0.0001 || height < 0.0001, $"preset {preset}");
                }
            }
        }
        Assert.Equal("4 câmeras · grade", Layouts.Label(1));
        Assert.Equal("6 câmeras · destaque", Layouts.Label(8));
        Assert.Equal("4 câmeras · faixa inferior", Layouts.Label(13));
        Assert.Equal(13, Layouts.Index(13, 4));
        Assert.Equal(1, Layouts.Index(13, 99));
        Assert.Equal(1, Layouts.Index(null, 4));
    }

    [Fact]
    public void Mosaic_orders_channels_and_rejects_stale_frames()
    {
        var channels = Enumerable.Range(0, 18).Reverse().Select(n => new Channel((ushort)n, $"CAM {n + 1}")).ToList();
        Assert.Equal(new ushort[] { 0, 1, 2, 3 }, Mosaic.FirstChannels(channels, 4).Select(c => c.Number));
        Assert.Equal(16, Mosaic.FirstChannels(channels, 16).Count);
        Assert.Equal(2, Mosaic.FirstChannels(channels.Take(2), 4).Count);
        Assert.Equal(TimeSpan.FromSeconds(2), Mosaic.RetryDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(16), Mosaic.RetryDelay(100));
        var first = new MosaicSlot(); var second = new MosaicSlot();
        first.Assign(new Binding(1, 0, "Fixture"), QualityMode.Sd);
        second.Assign(new Binding(2, 3, "Outro"), QualityMode.Sd);
        var old = first.Generation; var other = second.Generation;
        first.Assign(new Binding(2, 5, "Novo"), QualityMode.Sd);
        Assert.False(first.Accepts(old));
        first.Clear();
        Assert.False(first.Accepts(first.Generation));
        Assert.True(second.Accepts(other));
        Assert.Equal(3, second.Binding!.Channel);
        var qualitySlot = new MosaicSlot(); qualitySlot.Assign(new Binding(1, 0, "Q"), QualityMode.Sd);
        Assert.True(qualitySlot.SetQuality(QualityMode.Hd)); Assert.False(qualitySlot.SetQuality(QualityMode.Hd));
        var overridden = new MosaicSlot();
        overridden.Assign(new Binding(1, 0, "Override"), QualityMode.Sd, QualityMode.Hd);
        Assert.Equal(QualityMode.Hd, overridden.Mode);
        Assert.Equal(QualityMode.Hd, overridden.QualityOverride);
        Assert.False(overridden.SetQualityOverride(QualityMode.Hd, QualityMode.Sd));
        Assert.Equal(QualityMode.Hd, overridden.QualityOverride);
        Assert.True(overridden.SetQualityOverride(QualityMode.Sd, QualityMode.Hd));
        Assert.Equal(QualityMode.Sd, overridden.Mode);
        Assert.False(overridden.SetQualityOverride(null, QualityMode.Sd));
        Assert.Null(overridden.QualityOverride);
        Assert.True(overridden.SetQualityOverride(null, QualityMode.Hd));
        overridden.SetQualityOverride(QualityMode.HdFull, QualityMode.Hd);
        overridden.Assign(new Binding(1, 0, "Outro"), QualityMode.Sd);
        Assert.Null(overridden.QualityOverride);
        Assert.Equal(QualityMode.Sd, overridden.Mode);
        Assert.Equal(QualityMode.Sd, QualityModes.FromSavedIndex(0));
        Assert.Equal(QualityMode.Hd, QualityModes.FromSavedIndex(2));
        Assert.Equal(1, QualityMode.Sd.SavedIndex()); Assert.Equal(2, QualityMode.Hd.SavedIndex());
        Assert.Equal(QualityMode.HdFull, QualityModes.FromSavedIndex(3));
        Assert.Equal(QualityMode.Auto, QualityModes.FromSavedIndex(4));
        Assert.Equal(3, QualityMode.HdFull.SavedIndex()); Assert.Equal(4, QualityMode.Auto.SavedIndex());
        Assert.Equal("HD+", QualityMode.HdFull.Label()); Assert.Equal("Auto", QualityMode.Auto.Label());
        Assert.Equal(QualityMode.HdFull, QualityMode.Auto.Resolve(1));
        Assert.Equal(QualityMode.Hd, QualityMode.Auto.Resolve(4));
        Assert.Equal(QualityMode.Sd, QualityMode.Auto.Resolve(9));
        Assert.Equal(QualityMode.HdFull, QualityMode.HdFull.Resolve(64));
        Assert.Equal((1920, 1080), QualityMode.HdFull.MaxDecodeSize());
        Assert.Equal((1280, 720), QualityMode.Hd.MaxDecodeSize());
        Assert.Equal((960, 540), QualityMode.Sd.MaxDecodeSize());
        Assert.True(QualityMode.Hd.IsMainStream()); Assert.True(QualityMode.HdFull.IsMainStream());
        Assert.False(QualityMode.Sd.IsMainStream()); Assert.False(QualityMode.Auto.IsMainStream());
    }

    [Fact]
    public void Custom_layout_grids_cover_the_viewport_and_clamp_columns_and_rows()
    {
        Assert.Equal(18, Layouts.CustomPreset);
        for (var columns = 1; columns <= 8; columns++)
        for (var rows = 1; rows <= 8; rows++)
        {
            Assert.Equal(columns * rows, Layouts.CustomCount(columns, rows));
            var cells = Layouts.CustomRectangles(columns, rows);
            Assert.Equal(columns * rows, cells.Count);
            Assert.Equal(cells, Layouts.Rectangles(Layouts.CustomPreset, columns, rows));
            Assert.InRange(Math.Abs(cells.Sum(c => c.Width * c.Height) - 1.0), 0, 0.0001);
            for (var i = 0; i < cells.Count; i++)
            {
                var a = cells[i];
                Assert.True(a.X >= 0 && a.Y >= 0 && a.Width > 0 && a.Height > 0);
                Assert.True(a.X + a.Width <= 1.0001 && a.Y + a.Height <= 1.0001);
                Assert.Equal(1.0 / columns, a.Width, 6);
                Assert.Equal(1.0 / rows, a.Height, 6);
                foreach (var b in cells.Skip(i + 1))
                {
                    var overlapWidth = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
                    var overlapHeight = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
                    Assert.True(overlapWidth < 0.0001 || overlapHeight < 0.0001, $"custom {columns}x{rows}");
                }
            }
        }
        Assert.Equal(8, Layouts.CustomCount(0, 99));
        Assert.Equal(1, Layouts.CustomCount(0, 1));
        Assert.Equal(8, Layouts.CustomCount(99, 1));
        Assert.Equal(64, Layouts.CustomCount(99, 99));
        Assert.Equal(8, Layouts.CustomRectangles(99, 0).Count);
        var wide = Layouts.CustomRectangles(4, 2);
        Assert.Equal(new TileRect(0, 0, 0.25, 0.5), wide[0]);
        Assert.Equal(new TileRect(0.75, 0.5, 0.25, 0.5), wide[7]);
    }

    [Fact]
    public void Preferences_round_trip_keep_hidden_slots_and_restore_quality()
    {
        for (var preset = 0; preset < Layouts.Counts.Length; preset++)
        {
            var view = new ViewPreferences { Layout = Layouts.Counts[preset], LayoutPreset = preset };
            var loaded = Preferences.Parse(new Preferences { View = view }.Serialize());
            Assert.Equal(preset, loaded.View.Preset());
            Assert.Equal(Layouts.Counts[preset], loaded.View.LayoutSize());
        }
        var hidden = new ViewPreferences
        {
            Layout = 1, LayoutPreset = 0, Selected = 4, Expanded = true,
            Slots = Enumerable.Range(0, 4).Select(i => (SavedSlot?)new SavedSlot { Device = 1, Address = "fixture", Channel = (ushort)i, Quality = 1 }).ToList(),
        };
        var roundTrip = Preferences.Parse(new Preferences { View = hidden }.Serialize()).View;
        Assert.Equal(1, roundTrip.LayoutSize());
        Assert.Equal(0, roundTrip.SelectedClamped());
        Assert.Equal(4, roundTrip.Slots.Count(s => s is not null));
        Assert.True(roundTrip.Expanded);
        Assert.True(roundTrip.ShowCameraName);
        Assert.False(Preferences.Parse("{\"view\":{\"show_camera_name\":false}}").View.ShowCameraName);
        var defaults = Preferences.Parse("{}");
        Assert.True(defaults.Gpu); Assert.True(defaults.Restore); Assert.False(defaults.Startup); Assert.Equal(4, defaults.View.Layout);
        Assert.True(defaults.View.PanelVisible); Assert.Equal(224, defaults.View.PanelWidth);
        Assert.True(defaults.View.ShowCameraName);
        Assert.Equal(3, defaults.View.CustomColumns); Assert.Equal(3, defaults.View.CustomRows);
        var custom = new ViewPreferences
        {
            LayoutPreset = Layouts.CustomPreset, CustomColumns = 5, CustomRows = 2, Layout = 10, Selected = 99,
            PanelVisible = false, PanelWidth = 300,
        };
        var loadedCustom = Preferences.Parse(new Preferences { View = custom }.Serialize()).View;
        Assert.Equal(Layouts.CustomPreset, loadedCustom.Preset());
        Assert.Equal(10, loadedCustom.LayoutSize());
        Assert.Equal(9, loadedCustom.SelectedClamped());
        Assert.False(loadedCustom.PanelVisible); Assert.Equal(300, loadedCustom.PanelWidth);
        Assert.Equal(5, loadedCustom.CustomColumns); Assert.Equal(2, loadedCustom.CustomRows);
        var outOfRange = Preferences.Parse("{\"view\":{\"layout_preset\":18,\"custom_columns\":0,\"custom_rows\":99,\"layout\":64}}").View;
        Assert.Equal(Layouts.CustomPreset, outOfRange.Preset());
        Assert.Equal(8, outOfRange.LayoutSize());
        var bounded = Preferences.Parse("{\"view\":{\"layout\":99,\"selected\":100}}");
        Assert.Equal(4, bounded.View.LayoutSize()); Assert.Equal(3, bounded.View.SelectedClamped());
        var legacy = Preferences.Parse("{\"view\":{\"slots\":[null,{\"device\":1,\"address\":\"x\",\"channel\":0,\"quality\":2}]}}");
        Assert.Equal(QualityMode.Hd, legacy.View.ResolvedQuality);
        Assert.Equal(2, legacy.View.Slots[1]!.Quality);
        Assert.Null(legacy.View.Slots[1]!.QualityOverride);
        var overrideRoundTrip = Preferences.Parse(new Preferences { View = new ViewPreferences { Slots = [new SavedSlot { Device = 1, Address = "x", Channel = 2, Quality = 2, QualityOverride = 3 }] } }.Serialize()).View;
        Assert.Equal(3, overrideRoundTrip.Slots[0]!.QualityOverride);
        Assert.Equal(2, overrideRoundTrip.Slots[0]!.Quality);
        legacy.View.Quality = 1; Assert.Equal(QualityMode.Sd, legacy.View.ResolvedQuality);
        legacy.View.Quality = 0; Assert.Equal(QualityMode.Sd, legacy.View.ResolvedQuality);
        var json = new Preferences { View = hidden }.Serialize();
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"layout_preset\":0", json);
        Assert.Contains("null", json);
    }

    [Fact]
    public void Saved_slots_only_resolve_unchanged_device_address_and_existing_channel()
    {
        var device = new Device(7, new DeviceDraft { Connection = ConnectionMode.P2p, Address = "TESTSERIAL", Name = "Fixture", Username = "fixture", Channels = [new Channel(2, "Entrada")] });
        var saved = new SavedSlot { Device = 7, Address = "TESTSERIAL", Channel = 2, Quality = 0 };
        Assert.NotNull(saved.Resolve([device]));
        var changed = new Device(7, device.Config.Clone()); changed.Config.Address = "OTHER";
        Assert.Null(saved.Resolve([changed]));
        var removed = new Device(7, device.Config.Clone()); removed.Config.Channels.Clear();
        Assert.Null(saved.Resolve([removed]));
    }

    [Fact]
    public void Export_names_are_clipped_and_sanitized()
    {
        var (start, end) = RecordingPeriod.Parse("2026-10-26 13:39:36", "2026-10-26 13:44:36");
        Assert.Equal("Marinello-CAM 2-2026-10-26-13-39-36-13-44-36.mp4", ExportName.Filename("Marinello", "CAM 2", start, end));
        Assert.Equal("Loja-Entrada-CAM-2-2026-10-26-13-39-36-13-44-36.mp4", ExportName.Filename("Loja/Entrada", "CAM:2?", start, end));
        Assert.Equal("Dispositivo-Canal-2026-10-26-13-39-36-13-44-36.mp4", ExportName.Filename("...", "", start, end));
        var longName = ExportName.Filename(string.Concat(Enumerable.Repeat("\U0001F600", 200)), new string('x', 400), start, end);
        Assert.True(longName.EnumerateRunes().Count() < 255);
    }

    [Fact]
    public void Calendar_starts_on_sunday_and_handles_leap_years()
    {
        var october = CalendarMath.Cells(2026, 10, (2026, 10, 26), (2026, 10, 26));
        Assert.Equal(42, october.Count);
        Assert.All(october.Take(4), d => Assert.Equal(0, d.Number));
        Assert.Equal(1, october[4].Number); Assert.Equal(31, october[34].Number);
        Assert.Equal(1, october.Count(d => d.Selected && d.Today));
        Assert.Equal(29, CalendarMath.Cells(2024, 2, (0, 0, 0), (0, 0, 0)).Count(d => d.Number > 0));
        Assert.Equal(28, CalendarMath.Cells(2026, 2, (0, 0, 0), (0, 0, 0)).Count(d => d.Number > 0));
        Assert.Equal(1, CalendarMath.Cells(2026, 11, (0, 0, 0), (0, 0, 0))[0].Number);
        Assert.Equal((2027, 1), CalendarMath.Shift(2026, 12, 1));
        Assert.Equal((2025, 12), CalendarMath.Shift(2026, 1, -1));
        Assert.Null(CalendarMath.Shift(2000, 1, -1));
        Assert.Null(CalendarMath.Shift(2099, 12, 1));
    }
}
