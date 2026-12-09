using RateTray.Localization;
using RateTray.Providers;

namespace RateTray.Tests;

public class AgyUsageProviderTests
{
    /// <summary>`agy -p /usage --output-format json`, as the CLI printed it (descriptions trimmed).</summary>
    private const string Payload = """
    {"conversation_id":"","status":"SUCCESS","response":"Gemini Models\tWeekly Limit Remaining\t96%\n","duration_seconds":0,"num_turns":0,"command":{"name":"usage","data":{"description":"...","groups":[{"name":"Gemini Models","buckets":[{"id":"gemini-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.9565927982330322,"reset_time":"2026-12-13T12:23:35Z"},{"id":"gemini-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":0.8563711047172546,"reset_time":"2026-12-06T17:23:35Z"}]},{"name":"Claude and GPT models","buckets":[{"id":"3p-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"},{"id":"3p-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}]}]}}}
    """;

    public AgyUsageProviderTests() => Loc.Use("en");

    [Fact]
    public void Parse_turns_every_bucket_into_a_reading()
    {
        Assert.Equal(
            ["agy.gemini_weekly", "agy.gemini_5h", "agy.3p_weekly", "agy.3p_5h"],
            AgyUsageProvider.Parse(Payload).Select(r => r.Id));
    }

    [Fact]
    public void Parse_reports_used_percent_from_the_remaining_fraction()
    {
        var gemini5h = AgyUsageProvider.Parse(Payload).Single(r => r.Id == "agy.gemini_5h");

        Assert.Equal(14.4, gemini5h.Percent, precision: 1);
        Assert.Equal(TimeSpan.FromHours(5), gemini5h.Window);
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 17, 23, 35, TimeSpan.Zero), gemini5h.ResetsAt);
        Assert.Equal("Antigravity", gemini5h.Group);
    }

    [Fact]
    public void Parse_reads_an_epoch_reset_as_no_reset()
    {
        var untouched = AgyUsageProvider.Parse(Payload).Single(r => r.Id == "agy.3p_weekly");

        Assert.Equal(0, untouched.Percent);
        Assert.Null(untouched.ResetsAt);
    }

    [Fact]
    public void Parse_drops_the_models_suffix_from_the_label()
    {
        Assert.Equal("Week · Claude and GPT",
            AgyUsageProvider.Parse(Payload).Single(r => r.Id == "agy.3p_weekly").Label);
    }

    [Fact]
    public void Parse_skips_log_lines_before_the_json()
    {
        Assert.Equal(4, AgyUsageProvider.Parse("warming up\r\n" + Payload).Count);
    }

    /// <summary>A model reply means /usage was not run as a command — never read numbers out of it.</summary>
    [Fact]
    public void Parse_rejects_a_model_reply()
    {
        const string reply = """{"conversation_id":"x","status":"SUCCESS","response":"It looks like...","num_turns":1}""";

        Assert.Throws<AgyNotUsageException>(() => AgyUsageProvider.Parse(reply));
    }

    [Fact]
    public void Parse_reports_a_failed_command_instead_of_reading_it()
    {
        var failed = Payload.Replace("\"status\":\"SUCCESS\"", "\"status\":\"ERROR\",\"error\":\"quota service unavailable\"");

        var ex = Assert.Throws<InvalidOperationException>(() => AgyUsageProvider.Parse(failed));
        Assert.Equal("quota service unavailable", ex.Message);
    }

    [Fact]
    public void Parse_ignores_a_json_log_line_after_the_document()
    {
        Assert.Equal(4, AgyUsageProvider.Parse(Payload + "\n{\"level\":\"debug\"}").Count);
    }

    [Fact]
    public void Parse_keeps_its_buckets_when_one_field_has_an_unexpected_type()
    {
        var numericReset = Payload.Replace("\"reset_time\":\"2026-12-06T17:23:35Z\"", "\"reset_time\":1796570615");

        var readings = AgyUsageProvider.Parse(numericReset);

        Assert.Equal(4, readings.Count);
        Assert.Null(readings.Single(r => r.Id == "agy.gemini_5h").ResetsAt);
    }

    [Fact]
    public void Parse_keeps_colliding_bucket_ids_apart()
    {
        var clash = Payload.Replace("\"id\":\"3p-weekly\"", "\"id\":\"gemini_weekly\"");

        Assert.Equal(
            ["agy.gemini_weekly", "agy.gemini_5h", "agy.gemini_weekly.2", "agy.3p_5h"],
            AgyUsageProvider.Parse(clash).Select(r => r.Id));
    }

    [Fact]
    public void Parse_treats_only_the_epoch_itself_as_no_reset()
    {
        var early = Payload.Replace("\"id\":\"3p-weekly\",\"name\":\"Weekly Limit Remaining\",\"window\":\"weekly\",\"remaining_fraction\":1,\"reset_time\":\"1970-01-01T00:00:00Z\"",
            "\"id\":\"3p-weekly\",\"name\":\"Weekly Limit Remaining\",\"window\":\"weekly\",\"remaining_fraction\":1,\"reset_time\":\"1970-01-02T00:00:00Z\"");

        Assert.NotNull(AgyUsageProvider.Parse(early).Single(r => r.Id == "agy.3p_weekly").ResetsAt);
    }

    [Fact]
    public void Holding_off_the_updater_bumps_an_old_stamp_to_now()
    {
        // agy starts its console-flashing updater once last_check.timestamp is 15 minutes old.
        var dir = Directory.CreateTempSubdirectory("ratetray-agy-").FullName;
        try
        {
            var stamp = Path.Combine(dir, "last_check.timestamp");
            File.WriteAllText(stamp, "");
            File.SetLastWriteTimeUtc(stamp, DateTime.UtcNow.AddHours(-1));

            AgyUsageProvider.HoldOffUpdater(dir);

            Assert.True(DateTime.UtcNow - File.GetLastWriteTimeUtc(stamp) < TimeSpan.FromMinutes(1));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Holding_off_the_updater_creates_a_missing_stamp()
    {
        var dir = Directory.CreateTempSubdirectory("ratetray-agy-").FullName;
        try
        {
            AgyUsageProvider.HoldOffUpdater(dir);

            Assert.True(File.Exists(Path.Combine(dir, "last_check.timestamp")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Holding_off_the_updater_leaves_a_machine_without_agy_alone()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ratetray-agy-missing-" + Guid.NewGuid().ToString("N"));

        AgyUsageProvider.HoldOffUpdater(dir);

        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void The_updater_is_held_off_by_default()
    {
        Assert.True(new RateTray.Configuration.AgyOptions().SuppressUpdater);
    }
}
