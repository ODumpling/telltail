using TellTail.Core.Events;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// <see cref="SignalFilter"/> on signals built directly, so groups can differ by case as they could after a race (saving
/// re-spells a group alike): they are still one group, named by its lowest-id signal.
/// </summary>
public sealed class SignalFilterTests
{
    private static Signal Signal(int id, string title, string filter, string? group) =>
        new() { Id = id, Title = title, Filter = filter, Group = group };

    private static readonly Signal Api = Signal(5, "api", "@Service = 'api'", "service");
    private static readonly Signal Web = Signal(3, "web", "@Service = 'web'", "Service");
    private static readonly Signal Error = Signal(4, "Error", "@Level = 'Error'", "Level");
    private static readonly Signal Warning = Signal(9, "Warning", "@Level = 'Warning'", "LEVEL");
    private static readonly Signal Keep = Signal(7, "Keep", "'keep'", null);

    private static LogEvent Event(string message, string service, string level) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = DateTimeOffset.UtcNow,
        IngestedAt = DateTimeOffset.UtcNow,
        Level = level,
        MessageTemplate = message,
        Message = message,
        TemplateHash = 0,
        Service = service,
    };

    private static readonly LogEvent[] Events =
    [
        Event("keep 1", "api", "Error"),
        Event("keep 2", "web", "Warning"),
        Event("keep 3", "db", "Error"),
        Event("drop", "api", "Information"),
    ];

    private static string[] Matching(IEnumerable<Signal> signals, string? filter = null)
    {
        var (combined, error) = SignalFilter.Combine(signals, filter is null ? null : TqlParser.Parse(filter));
        Assert.Null(error);
        return [.. Events.Where(EventPredicate.Compile(combined!)).Select(e => e.Message)];
    }

    [Fact]
    public void Groups_that_differ_only_by_case_are_ored_as_one_group()
    {
        Assert.Equal(["keep 1", "keep 2", "drop"], Matching([Api, Web]));
        Assert.Equal(["keep 1", "keep 2", "keep 3"], Matching([Error, Warning]));
        Assert.Equal(["keep 1", "keep 2"], Matching([Api, Web, Error, Warning]));
        Assert.Equal(["keep 1", "keep 2"], Matching([Keep, Api, Web, Warning, Error]));
        Assert.Equal(["keep 2"], Matching([Api, Web, Error, Warning], "@Service = 'web'"));
    }

    [Fact]
    public void Arrange_puts_ungrouped_signals_first_then_each_group_by_name_named_by_its_lowest_id_signal()
    {
        var arranged = SignalFilter.Arrange([Warning, Api, Keep, Error, Web, Api]);

        Assert.Equal<string?>([null, "Level", "Service"], arranged.Select(g => g.Group));
        Assert.Equal([[7], [4, 9], [3, 5]], arranged.Select(g => g.Signals.Select(s => s.Id).ToArray()));
        Assert.Equal("Service", SignalFilter.GroupName([Api, Web]));
        Assert.Equal("service", SignalFilter.GroupName([Api]));
        Assert.Null(SignalFilter.GroupName([Keep]));
    }

    [Fact]
    public void Describe_names_each_group_by_its_lowest_id_signal_whatever_the_selection_order()
    {
        Assert.Equal("Keep · Level: Error or Warning · Service: web or api", SignalFilter.Describe([Api, Warning, Keep, Web, Error]));
        Assert.Equal("LEVEL: Warning", SignalFilter.Describe([Warning]));
        Assert.Null(SignalFilter.Describe([]));
    }
}
