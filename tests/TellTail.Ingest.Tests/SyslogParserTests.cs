using System.Globalization;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest.Syslog;

namespace TellTail.Ingest.Tests;

public sealed class SyslogParserTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private const string Bom = "﻿";

    [Fact]
    public void Rfc5424_example_without_structured_data_maps_every_header_field()
    {
        var e = SyslogParser.Parse(
            $"<34>1 2003-10-11T22:14:15.003Z mymachine.example.com su - ID47 - {Bom}'su root' failed for lonvick on /dev/pts/8", Now);

        Assert.Equal(new DateTimeOffset(2003, 10, 11, 22, 14, 15, 3, TimeSpan.Zero), e.Timestamp);
        Assert.Equal(Now, e.IngestedAt);
        Assert.Equal(LogLevels.Fatal, e.Level);
        Assert.Equal("'su root' failed for lonvick on /dev/pts/8", e.Message);
        Assert.Equal(e.Message, e.MessageTemplate);
        Assert.Equal(MessageTemplates.Hash(e.Message), e.TemplateHash);
        Assert.Equal("su", e.Service);
        Assert.Equal(new Dictionary<string, string> { ["host.name"] = "mymachine.example.com" }, e.Resource);
        Assert.Equal("auth", Text(e, "facility"));
        Assert.Equal("crit", Text(e, "severity"));
        Assert.Equal("ID47", Text(e, "msgid"));
        Assert.Equal(3, e.Attributes.Count);
    }

    [Fact]
    public void Rfc5424_offset_time_with_microseconds_and_a_process_id()
    {
        var e = SyslogParser.Parse("<165>1 2003-08-24T05:14:15.000003-07:00 192.0.2.1 myproc 8710 - - %% It's time to make the do-nuts.", Now);

        Assert.Equal(new DateTimeOffset(2003, 8, 24, 12, 14, 15, TimeSpan.Zero).AddTicks(30), e.Timestamp);
        Assert.Equal(TimeSpan.Zero, e.Timestamp.Offset);
        Assert.Equal(LogLevels.Information, e.Level);
        Assert.Equal("local4", Text(e, "facility"));
        Assert.Equal("notice", Text(e, "severity"));
        Assert.Equal("myproc", e.Service);
        Assert.Equal("192.0.2.1", e.Resource["host.name"]);
        Assert.Equal("8710", e.Resource["process.pid"]);
        Assert.False(e.Attributes.ContainsKey("msgid"));
        Assert.Equal("%% It's time to make the do-nuts.", e.Message);
    }

    [Fact]
    public void Rfc5424_structured_data_params_become_properties_named_by_element_and_param()
    {
        var e = SyslogParser.Parse(
            $"<165>1 2003-10-11T22:14:15.003Z mymachine.example.com evntslog - ID47 [exampleSDID@32473 iut=\"3\" eventSource=\"Application\" eventID=\"1011\"] {Bom}An application event log entry...",
            Now);

        Assert.Equal("evntslog", e.Service);
        Assert.Equal("3", Text(e, "exampleSDID@32473.iut"));
        Assert.Equal("Application", Text(e, "exampleSDID@32473.eventSource"));
        Assert.Equal("1011", Text(e, "exampleSDID@32473.eventID"));
        Assert.Equal("An application event log entry...", e.Message);
    }

    [Fact]
    public void Rfc5424_several_elements_and_no_message()
    {
        var e = SyslogParser.Parse(
            "<165>1 2003-10-11T22:14:15.003Z mymachine.example.com evntslog - ID47 [exampleSDID@32473 iut=\"3\" eventSource=\"Application\" eventID=\"1011\"][examplePriority@32473 class=\"high\"]",
            Now);

        Assert.Equal("3", Text(e, "exampleSDID@32473.iut"));
        Assert.Equal("high", Text(e, "examplePriority@32473.class"));
        Assert.Equal("", e.Message);
    }

    [Fact]
    public void Rfc5424_param_values_unescape_quote_backslash_and_bracket_only()
    {
        var e = SyslogParser.Parse("""<14>1 - host app - - [x@1 v="a\"b\\c\]d\ne" w="[ok]"] message""", Now);

        Assert.Equal("""a"b\c]d\ne""", Text(e, "x@1.v"));
        Assert.Equal("[ok]", Text(e, "x@1.w"));
        Assert.Equal("message", e.Message);
    }

    [Fact]
    public void Rfc5424_repeated_params_become_an_array_and_an_empty_element_true()
    {
        var e = SyslogParser.Parse("""<14>1 - - - - - [origin ip="10.0.0.1" ip="10.0.0.2" software="x"][flag@1] text""", Now);

        Assert.Equal(["10.0.0.1", "10.0.0.2"], e.Attributes["origin.ip"].EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("x", Text(e, "origin.software"));
        Assert.Equal(JsonValueKind.True, e.Attributes["flag@1"].ValueKind);
        Assert.Equal("text", e.Message);
    }

    [Fact]
    public void Rfc5424_structured_data_past_the_cap_is_skipped_and_marked()
    {
        var parameters = string.Concat(Enumerable.Range(0, SyslogParser.MaxStructuredData + 50).Select(i => $" p{i}=\"\""));
        var e = SyslogParser.Parse($"<14>1 - - - - - [a@1{parameters}][b@1][c@1 q=\"x\"] text", Now);

        Assert.Equal(SyslogParser.MaxStructuredData, e.Attributes.Keys.Count(k => k.StartsWith("a@1.", StringComparison.Ordinal)));
        Assert.True(e.Attributes.ContainsKey($"a@1.p{SyslogParser.MaxStructuredData - 1}"));
        Assert.False(e.Attributes.ContainsKey($"a@1.p{SyslogParser.MaxStructuredData}"));
        Assert.False(e.Attributes.ContainsKey("b@1"));
        Assert.False(e.Attributes.ContainsKey("c@1.q"));
        Assert.Equal(JsonValueKind.True, e.Attributes["sd.truncated"].ValueKind);
        Assert.Equal("text", e.Message);

        // Repeated values count too.
        var repeated = string.Concat(Enumerable.Repeat(" ip=\"1\"", SyslogParser.MaxStructuredData + 1));
        var r = SyslogParser.Parse($"<14>1 - - - - - [o{repeated}] text", Now);
        Assert.Equal(SyslogParser.MaxStructuredData, r.Attributes["o.ip"].GetArrayLength());
        Assert.True(r.Attributes.ContainsKey("sd.truncated"));

        // At the cap, nothing is skipped.
        var full = string.Concat(Enumerable.Range(0, SyslogParser.MaxStructuredData).Select(i => $" p{i}=\"\""));
        Assert.False(SyslogParser.Parse($"<14>1 - - - - - [a@1{full}] text", Now).Attributes.ContainsKey("sd.truncated"));
    }

    [Fact]
    public void Rfc5424_nil_values_leave_fields_unset_and_time_defaults_to_receipt()
    {
        var e = SyslogParser.Parse("<13>1 - - - - - -", Now);

        Assert.Equal(Now, e.Timestamp);
        Assert.Null(e.Service);
        Assert.Empty(e.Resource);
        Assert.Equal(["facility", "severity"], e.Attributes.Keys.Order());
        Assert.Equal("", e.Message);
    }

    [Fact]
    public void Rfc5424_header_cut_short_keeps_what_was_read()
    {
        var e = SyslogParser.Parse("<13>1 2026-12-01T10:00:00Z host", Now);

        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), e.Timestamp);
        Assert.Equal("host", e.Resource["host.name"]);
        Assert.Equal("", e.Message);
    }

    [Fact]
    public void Rfc5424_malformed_structured_data_stays_in_the_message()
    {
        var e = SyslogParser.Parse("<13>1 - host app - - [broken p=\"x] rest", Now);

        Assert.Equal("app", e.Service);
        Assert.Equal("[broken p=\"x] rest", e.Message);
        Assert.False(e.Attributes.ContainsKey("broken.p"));

        // Names longer than MaxStructuredDataName are malformed too.
        var id = new string('i', SyslogParser.MaxStructuredDataName);
        Assert.Equal("1", Text(SyslogParser.Parse($"<13>1 - - - - - [{id} p=\"1\"] rest", Now), $"{id}.p"));
        var longer = SyslogParser.Parse($"<13>1 - - - - - [{id}i p=\"1\"] rest", Now);
        Assert.Equal($"[{id}i p=\"1\"] rest", longer.Message);
    }

    [Theory]
    [InlineData("<13>1 not-a-time host app - - - msg", SyslogFormat.Rfc5424)] // Auto: RFC 3164
    [InlineData("<13>1 1969-12-31T23:59:59Z host app - - - msg", SyslogFormat.Auto)]
    [InlineData("<13>1 2200-01-01T00:00:00Z host app - - - msg", SyslogFormat.Auto)]
    public void Rfc5424_unreadable_or_out_of_range_time_is_the_receipt_time(string message, SyslogFormat format)
    {
        var e = SyslogParser.Parse(message, Now, format);

        Assert.Equal(Now, e.Timestamp);
        Assert.Equal("msg", e.Message);
    }

    [Fact]
    public void Rfc3164_with_hostname_and_tag()
    {
        var e = SyslogParser.Parse("<34>Oct 11 22:14:15 mymachine su: 'su root' failed for lonvick on /dev/pts/8", Now);

        Assert.Equal(new DateTimeOffset(2026, 10, 11, 22, 14, 15, TimeSpan.Zero), e.Timestamp);
        Assert.Equal(LogLevels.Fatal, e.Level);
        Assert.Equal("auth", Text(e, "facility"));
        Assert.Equal("su", e.Service);
        Assert.Equal("mymachine", e.Resource["host.name"]);
        Assert.False(e.Resource.ContainsKey("process.pid"));
        Assert.Equal("'su root' failed for lonvick on /dev/pts/8", e.Message);
    }

    [Fact]
    public void Rfc3164_tag_with_pid_and_space_padded_day()
    {
        var e = SyslogParser.Parse("<86>Feb  5 17:32:18 10.0.0.99 sshd[1234]: Accepted publickey for root", Now);

        Assert.Equal(new DateTimeOffset(2026, 2, 5, 17, 32, 18, TimeSpan.Zero), e.Timestamp);
        Assert.Equal("authpriv", Text(e, "facility"));
        Assert.Equal("info", Text(e, "severity"));
        Assert.Equal("sshd", e.Service);
        Assert.Equal("10.0.0.99", e.Resource["host.name"]);
        Assert.Equal("1234", e.Resource["process.pid"]);
        Assert.Equal("Accepted publickey for root", e.Message);
    }

    [Fact]
    public void Rfc3164_without_hostname_takes_the_default_host()
    {
        var e = SyslogParser.Parse("<13>Feb  5 17:32:18 postfix/smtpd[99]: connect from unknown", Now, defaultHost: "192.0.2.7");

        Assert.Equal("postfix/smtpd", e.Service);
        Assert.Equal("99", e.Resource["process.pid"]);
        Assert.Equal("192.0.2.7", e.Resource["host.name"]);
        Assert.Equal("connect from unknown", e.Message);
    }

    [Fact]
    public void Rfc3164_with_iso_timestamp()
    {
        var e = SyslogParser.Parse("<11>2026-12-01T10:00:00.250+01:00 router1 kernel: link down", Now);

        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, 250, TimeSpan.Zero), e.Timestamp);
        Assert.Equal(LogLevels.Error, e.Level);
        Assert.Equal("router1", e.Resource["host.name"]);
        Assert.Equal("kernel", e.Service);
        Assert.Equal("link down", e.Message);
    }

    [Fact]
    public void Rfc3164_with_a_year_and_fraction()
    {
        var e = SyslogParser.Parse("<12>Jan 05 2024 10:00:00.5 fw1 : %LINK-4-DOWN: interface down", Now);

        Assert.Equal(new DateTimeOffset(2024, 1, 5, 10, 0, 0, 500, TimeSpan.Zero), e.Timestamp);
        Assert.Equal(LogLevels.Warning, e.Level);
        Assert.Equal("fw1", e.Resource["host.name"]);
        Assert.Null(e.Service);
        Assert.Equal("%LINK-4-DOWN: interface down", e.Message);
    }

    [Fact]
    public void Rfc3164_without_pri_has_no_facility_and_information_level()
    {
        var e = SyslogParser.Parse("Oct 11 22:14:15 host app: hello", Now);

        Assert.Equal(LogLevels.Information, e.Level);
        Assert.Empty(e.Attributes);
        Assert.Equal("host", e.Resource["host.name"]);
        Assert.Equal("app", e.Service);
        Assert.Equal("hello", e.Message);
    }

    [Fact]
    public void Rfc3164_without_timestamp_reads_a_tag_but_no_host()
    {
        var e = SyslogParser.Parse("<13>app[7]: hello there", Now);

        Assert.Equal(Now, e.Timestamp);
        Assert.Equal("app", e.Service);
        Assert.Equal("7", e.Resource["process.pid"]);
        Assert.False(e.Resource.ContainsKey("host.name"));
        Assert.Equal("hello there", e.Message);
    }

    [Theory]
    [InlineData("just some text", "just some text")]
    [InlineData("<13>just some text", "just some text")]
    [InlineData("<192>1 - - - - - - text", "<192>1 - - - - - - text")]
    [InlineData("<013>text", "<013>text")]
    [InlineData("<189>123: *Mar  1 18:46:11.123: %SYS-5-CONFIG_I: Configured", "123: *Mar  1 18:46:11.123: %SYS-5-CONFIG_I: Configured")]
    [InlineData("<13>Feb 30 10:00:00 host app: x", "Feb 30 10:00:00 host app: x")]
    [InlineData("<13>Feb 29 10:00:00 host app: x", "Feb 29 10:00:00 host app: x")]
    [InlineData("", "")]
    public void Unparsable_input_is_the_message(string message, string expected)
    {
        var e = SyslogParser.Parse(message, Now);

        Assert.Equal(expected, e.Message);
        Assert.Equal(Now, e.Timestamp);
        Assert.Null(e.Service);
        Assert.Empty(e.Resource);
    }

    [Theory]
    [InlineData(0, "Fatal", "emerg")]
    [InlineData(1, "Fatal", "alert")]
    [InlineData(2, "Fatal", "crit")]
    [InlineData(3, "Error", "err")]
    [InlineData(4, "Warning", "warning")]
    [InlineData(5, "Information", "notice")]
    [InlineData(6, "Information", "info")]
    [InlineData(7, "Debug", "debug")]
    public void Severity_maps_to_level(int severity, string level, string name)
    {
        var e = SyslogParser.Parse($"<{(23 * 8) + severity}>1 - - - - - - x", Now);

        Assert.Equal(level, e.Level);
        Assert.Equal(name, Text(e, "severity"));
        Assert.Equal("local7", Text(e, "facility"));
    }

    [Theory]
    [InlineData("2027-01-01T00:00:05Z", "Dec 31 23:59:58", "2026-12-31T23:59:58Z")]
    [InlineData("2027-01-01T01:00:00Z", "Dec 31 23:00:00", "2026-12-31T23:00:00Z")]
    [InlineData("2026-12-31T22:00:00Z", "Jan  1 08:00:00", "2027-01-01T08:00:00Z")]
    [InlineData("2026-06-15T22:00:00Z", "Jun 15 23:00:00", "2026-06-15T23:00:00Z")]
    [InlineData("2026-06-15T00:00:00Z", "Jun 16 10:00:00", "2026-06-16T10:00:00Z")]
    [InlineData("2026-06-15T00:00:00Z", "Jun 17 00:00:00", "2026-06-17T00:00:00Z")] // a clock two days fast
    [InlineData("2026-06-15T00:00:00Z", "Jun 17 00:00:01", "2026-06-15T00:00:00Z")] // more than two days ahead: a wrong clock, read on arrival
    [InlineData("2026-12-05T00:00:00Z", "Dec  8 10:00:00", "2026-12-05T00:00:00Z")] // a clock three days fast
    [InlineData("2026-06-15T00:00:00Z", "Jul 17 00:00:00", "2025-07-17T00:00:00Z")] // more than 31 days ahead: last year
    [InlineData("2026-12-30T12:00:00Z", "Jan  1 10:00:00", "2027-01-01T10:00:00Z")] // a clock two days fast over New Year
    [InlineData("2026-12-05T12:00:00Z", "Feb  5 17:32:18", "2026-02-05T17:32:18Z")] // an old message, not one months ahead
    [InlineData("2026-12-05T12:00:00Z", "Jan  3 10:00:00", "2026-12-05T12:00:00Z")] // a device without a clock: on arrival, not weeks ahead
    [InlineData("2028-03-01T00:00:00Z", "Feb 29 10:00:00", "2028-02-29T10:00:00Z")]
    [InlineData("2029-01-15T00:00:00Z", "Feb 29 10:00:00", "2028-02-29T10:00:00Z")]
    [InlineData("2027-03-01T00:00:00Z", "Feb 28 10:00:00", "2027-02-28T10:00:00Z")]
    public void Rfc3164_time_without_a_year_takes_the_latest_year_at_most_two_days_ahead_or_the_arrival_time(string receivedAt, string stamp, string expected)
    {
        var e = SyslogParser.Parse($"<13>{stamp} host app: x", DateTimeOffset.Parse(receivedAt, CultureInfo.InvariantCulture));

        Assert.Equal(DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture), e.Timestamp);
        Assert.Equal("x", e.Message);
    }

    [Fact]
    public void Timestamps_without_an_offset_are_read_in_the_time_zone()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

        Assert.Equal(At("2026-12-05T09:00:00Z"), SyslogParser.Parse("<13>Dec  5 10:00:00 host app: x", Now, timeZone: berlin).Timestamp);
        Assert.Equal(At("2026-07-01T08:00:00Z"), SyslogParser.Parse("<13>Jul 01 2026 10:00:00 host app: x", Now, timeZone: berlin).Timestamp);
        Assert.Equal(At("2026-12-05T09:00:00Z"), SyslogParser.Parse("<13>2026-12-05T10:00:00 host app: x", Now, timeZone: berlin).Timestamp);
        Assert.Equal(At("2026-12-05T09:00:00Z"), SyslogParser.Parse("<13>1 2026-12-05T10:00:00 host app - - - x", Now, timeZone: berlin).Timestamp);

        // An offset (or Z) wins over the zone.
        Assert.Equal(At("2026-12-05T10:00:00Z"), SyslogParser.Parse("<13>1 2026-12-05T10:00:00Z host app - - - x", Now, timeZone: berlin).Timestamp);
        Assert.Equal(At("2026-12-05T08:00:00Z"), SyslogParser.Parse("<13>2026-12-05T10:00:00+02:00 host app: x", Now, timeZone: berlin).Timestamp);

        // The year is chosen in the zone: just after midnight on 1 January there, still 31 December in UTC.
        var e = SyslogParser.Parse("<13>Jan  1 00:20:00 host app: x", At("2026-12-31T23:30:00Z"), timeZone: berlin);
        Assert.Equal(At("2026-12-31T23:20:00Z"), e.Timestamp);
        Assert.Equal(TimeSpan.Zero, e.Timestamp.Offset);
    }

    [Theory]
    [InlineData("<166>%ASA-6-302013: Built outbound TCP connection", "%ASA-6-302013: Built outbound TCP connection")]
    [InlineData("<187>%LINK-3-UPDOWN: Interface Gi0/1, changed state to down", "%LINK-3-UPDOWN: Interface Gi0/1, changed state to down")]
    [InlineData("<166>Dec 05 2026 10:00:00: %ASA-6-302013: Built outbound TCP connection", "%ASA-6-302013: Built outbound TCP connection")]
    public void A_device_mnemonic_without_a_host_starts_the_message(string message, string expected)
    {
        var e = SyslogParser.Parse(message, Now);

        Assert.Equal(expected, e.Message);
        Assert.Null(e.Service);
    }

    [Theory]
    [InlineData("<13>2 errors found on disk", "2 errors found on disk")]
    [InlineData("<13>3 users logged in", "3 users logged in")]
    [InlineData("<13>1 users logged in", "1 users logged in")]
    [InlineData("<13>10 2026-12-01T10:00:00Z host app - - - msg", "10 2026-12-01T10:00:00Z host app - - - msg")]
    public void Auto_reads_text_starting_with_a_number_as_rfc3164(string message, string expected)
    {
        var e = SyslogParser.Parse(message, Now);

        Assert.Equal(expected, e.Message);
        Assert.Null(e.Service);
        Assert.Empty(e.Resource);
        Assert.Equal("user", Text(e, "facility"));
    }

    [Fact]
    public void Rfc3164_network_device_host_before_a_percent_message_is_the_host()
    {
        var e = SyslogParser.Parse("<187>Jan 1 00:00:00 router1: %LINK-3-UPDOWN: down", Now);

        Assert.Equal("router1", e.Resource["host.name"]);
        Assert.Null(e.Service);
        Assert.Equal("%LINK-3-UPDOWN: down", e.Message);
        Assert.Equal(LogLevels.Error, e.Level);

        var asa = SyslogParser.Parse("<166>Dec  5 10:00:00 fw1: %ASA-6-302013: Built outbound TCP connection", Now);
        Assert.Equal("fw1", asa.Resource["host.name"]);
        Assert.Null(asa.Service);
        Assert.Equal("%ASA-6-302013: Built outbound TCP connection", asa.Message);
    }

    [Theory]
    [InlineData("<85>Dec  5 10:00:00 sudo: %admin ALL=(ALL) ALL", "sudo", "%admin ALL=(ALL) ALL")]
    [InlineData("<14>Dec  5 10:00:00 app: %CPU 99", "app", "%CPU 99")]
    [InlineData("<14>Dec  5 10:00:00 app: %LINK-9-UPDOWN: no such severity", "app", "%LINK-9-UPDOWN: no such severity")]
    public void Rfc3164_percent_text_that_is_no_device_mnemonic_stays_tag_and_message(string line, string service, string message)
    {
        var e = SyslogParser.Parse(line, Now);

        Assert.Equal(service, e.Service);
        Assert.Equal(message, e.Message);
        Assert.False(e.Resource.ContainsKey("host.name"));
    }

    [Fact]
    public void Format_can_be_forced()
    {
        const string Line = "<13>1 2026-12-01T10:00:00Z host app - - - msg";

        var bsd = SyslogParser.Parse(Line, Now, SyslogFormat.Rfc3164);
        Assert.Null(bsd.Service);
        Assert.Equal("1 2026-12-01T10:00:00Z host app - - - msg", bsd.Message);

        var strict = SyslogParser.Parse("<13>Oct 11 22:14:15 host app: msg", Now, SyslogFormat.Rfc5424);
        Assert.Equal("Oct 11 22:14:15 host app: msg", strict.Message);
        Assert.Null(strict.Service);
        Assert.Equal(LogLevels.Information, strict.Level);
    }

    [Fact]
    public void Nul_characters_are_replaced_and_trailing_line_ends_dropped()
    {
        var e = SyslogParser.Parse("<13>1 - - app - - - a\0b\r\n\0", Now);

        Assert.Equal("a�b", e.Message);
    }

    [Fact]
    public void Bytes_are_read_as_utf8_with_invalid_sequences_replaced()
    {
        byte[] message = [.. "<13>1 - - app - - - "u8, 0xEF, 0xBB, 0xBF, .. "café "u8, 0xC3, 0x28];

        var e = SyslogParser.Parse(message, Now);

        Assert.Equal("café �(", e.Message);
    }

    [Fact]
    public void Each_event_gets_a_time_ordered_id()
    {
        var e = SyslogParser.Parse("<13>1 2026-12-01T10:00:00Z - - - - - x", Now);

        Assert.Equal(7, e.Id.Version);
    }

    private static string? Text(LogEvent e, string name) => e.Attributes[name].GetString();

    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
