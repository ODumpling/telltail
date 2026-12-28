using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Query;

namespace TellTail.Core.Access;

/// <summary>
/// One access policy as a scope reads it (stored as <c>TellTail.Data.Access.AccessPolicy</c>).
/// </summary>
/// <param name="Filter">A TQL filter on events and spans; null or blank for every row.</param>
/// <param name="Hidden">Attributes (<c>Email</c>, <c>`user.email`</c>) and resource attributes (<c>@Resource.host.name</c>) it hides, as TQL names them.</param>
/// <param name="MetricFilter">
/// A TQL filter on metric data points (<see cref="AccessScope.ParseMetricFilter"/>), which decides alone what the policy
/// lets through of metrics; null or blank for none (then <paramref name="Filter"/> is carried over when it can be).
/// </param>
public sealed record AccessRule(int Id, string Name, string? Filter, IReadOnlyList<string> Hidden, string? MetricFilter = null);

/// <summary>
/// What a caller may read (#181): the access policies that apply to them, combined. A caller no policy applies to (and
/// every Admin) is <see cref="Unrestricted"/>. A restricted caller reads only the events and spans matching
/// <see cref="EventFilter"/> / <see cref="SpanFilter"/> (ANDed into every read, before anything else of the query runs),
/// never sees <see cref="HiddenAttributes"/> or <see cref="HiddenResources"/> (removed from what is returned), and a query
/// of theirs that reads a hidden one is refused (<see cref="CheckReads"/>). Policies only ever narrow: several together
/// AND their filters and hide every name any of them hides.
/// </summary>
/// <remarks>
/// Reads go through the scoped read services (<see cref="ScopedEventQuery"/> and its siblings), which apply the scope
/// whoever calls them. Storage totals are refused to any restricted caller. Data that a row filter can't narrow (profiles unless the filter reads only where
/// they were sent from: <see cref="ResourceFilter"/>; metrics unless it reads only what is fixed per series or the policy
/// has a metric filter: <see cref="SeriesFilter"/>) is refused to a caller with one (<see cref="Demand"/>): an
/// <see cref="AccessDeniedException"/>.
/// A policy that no longer parses refuses everything (<see cref="Problem"/>) rather than being skipped.
/// </remarks>
public sealed class AccessScope
{
    private static readonly FrozenSet<string> NoNames = FrozenSet<string>.Empty;

    private Func<LogEvent, bool>? _matcher;

    private AccessScope(
        IReadOnlyList<AccessRule> rules, Predicate? events, Predicate? spans, FrozenSet<string> attributes, FrozenSet<string> resources, string? problem)
    {
        Rules = rules;
        EventFilter = events;
        SpanFilter = spans;
        HiddenAttributes = attributes;
        HiddenResources = resources;
        Problem = problem;
        Key = KeyOf(rules);
        ResourceFilter = events is not null && events.Properties().All(r => r.Property
            is ResourceProperty
            or BuiltInProperty { Field: BuiltIn.Service or BuiltIn.Environment or BuiltIn.Timestamp }) ? events : null;
        (SeriesFilter, _seriesAtTheirTime, SeriesReadsTime, RefusesSeries) = problem is null ? SeriesOf(rules) : (null, null, false, true);
        HiddenSeries = HiddenSeriesOf(attributes, resources);
        ChangesCase = new[] { events, spans, SeriesFilter }.Any(f => f is not null && EventPredicate.ChangesCase(f));
    }

    // The policies' conditions on data points, each tested at the point's own time only (RestrictMetricsAtTheirTime).
    private readonly Predicate? _seriesAtTheirTime;

    // What the policies let through of metrics (#428), ANDed: each policy's metric filter when it has one (alone: its
    // filter isn't carried over then), else its filter when that reads only what is fixed per series (#399), else nothing
    // when it has no filter. A policy with a filter that reads more, and no metric filter, refuses metrics. A metric filter
    // that reads the time lets through only the points whose whole interval it allows (#433: WholeInterval). Also the
    // same conditions with each point tested at its own time, and whether any reads the time.
    private static (Predicate? Filter, Predicate? AtTheirTime, bool ReadsTime, bool Refused) SeriesOf(IReadOnlyList<AccessRule> rules)
    {
        Predicate? series = null;
        Predicate? atTheirTime = null;
        var readsTime = false;
        foreach (var rule in rules)
        {
            if (!string.IsNullOrWhiteSpace(rule.MetricFilter))
            {
                // Of() parsed it already: one that doesn't parse is the scope's Problem, and this isn't reached.
                var filter = ParseMetricFilter(rule.MetricFilter);
                var timed = IntervalConditions.ReadsTime(filter);
                readsTime |= timed;
                series = And(series, timed ? new WholeInterval(filter, filter.Span) : filter);
                atTheirTime = And(atTheirTime, filter);
            }
            else if (!string.IsNullOrWhiteSpace(rule.Filter))
            {
                if (CarriedOver(rule.Filter) is not { } carried)
                {
                    return (null, null, false, true);
                }

                series = And(series, carried);
                atTheirTime = And(atTheirTime, carried);
            }
        }

        return (series, atTheirTime, readsTime, false);
    }

    // A policy's filter parsed for data points, when it reads only @Service, @Environment and @Resource.<key> both for
    // events and for data points: never a property of another meaning (an attribute, @Name). Nor a function of the
    // time, whatever it is written with: hour_of_day and day_of_week read the timestamp column (today they must name
    // @Timestamp, which the properties catch; this holds should one ever not). Null otherwise.
    private static Predicate? CarriedOver(string text)
    {
        static bool FixedPerSeries(Predicate filter) =>
            filter.Properties().All(r => r.Property is ResourceProperty or BuiltInProperty { Field: BuiltIn.Service or BuiltIn.Environment })
            && !filter.Nodes().Any(n => n is FunctionCall { Function: TqlFunction.HourOfDay or TqlFunction.DayOfWeek });

        try
        {
            return FixedPerSeries(ParseFilter(text, TqlTarget.Events)) && ParseFilter(text, TqlTarget.Metrics) is var metrics && FixedPerSeries(metrics)
                ? metrics
                : null;
        }
        catch (TqlException)
        {
            return null;
        }
    }

    /// <summary>What a metric filter that reads anything not fixed per series, and not the time, is told.</summary>
    public const string MetricFilterReadsMore =
        "A metric filter can read only what is fixed for a whole series (data-point attributes, @Name, @Service, @Environment, @Resource.<key>) and the time, as a time condition.";

    /// <summary>
    /// What a caller is told whose metric query found no point they may read, when there are cumulative ones at times their
    /// policies' metric filters allow (<see cref="RestrictMetricsAtTheirTime"/>).
    /// </summary>
    public const string CumulativeRefused =
        "Cumulative sums and histograms aren't available to you: an access policy's metric filter reads the time, and a cumulative point holds everything since its series started, so it can be let through only by a part of the filter that doesn't read the time. Gauges and delta sums and histograms are.";

    /// <summary>
    /// A policy's metric filter (#428) as TQL: a <see cref="ParseFilter"/> filter on data points
    /// (<see cref="TqlTarget.Metrics"/>) that reads what is fixed for a whole series, which the series id hashes:
    /// data-point attributes, <c>@Name</c>, <c>@Service</c>, <c>@Environment</c> (taken from the resource) and
    /// <c>@Resource.&lt;key&gt;</c>; and the time, only as <see cref="IntervalConditions"/> can test it over a point's whole
    /// interval (#433): <c>@Timestamp</c> compared with a time, <c>hour_of_day(@Timestamp)</c>, <c>day_of_week(@Timestamp)</c>
    /// (else <see cref="IntervalConditions.Refused"/>).
    /// </summary>
    /// <exception cref="TqlException">It doesn't parse, or reads anything else.</exception>
    public static Predicate ParseMetricFilter(string text)
    {
        var filter = ParseFilter(text, TqlTarget.Metrics);
        _ = IntervalConditions.ReadsTime(filter);
        foreach (var read in filter.Properties())
        {
            if (read.Property is not (AttributeProperty or ElementProperty or ResourceProperty
                or BuiltInProperty { Field: BuiltIn.Service or BuiltIn.Environment or BuiltIn.Name or BuiltIn.Timestamp }))
            {
                throw new TqlException(MetricFilterReadsMore, read.At);
            }
        }

        return filter;
    }

    // No hidden attribute's key is there, whatever its value (AttributesAbsent: one test of the point's set of keys, the same
    // as not has(key) and typeof(key) = null for each, #431); and not has(@Resource.key) for each hidden resource attribute
    // (its values are text, never null). Ordinal, for one result whatever the set's order.
    private static Predicate? HiddenSeriesOf(FrozenSet<string> attributes, FrozenSet<string> resources)
    {
        Predicate? excluded = attributes.Count == 0 ? null : new AttributesAbsent([.. attributes.Order(StringComparer.Ordinal)], default);
        foreach (var key in resources.Order(StringComparer.Ordinal))
        {
            excluded = And(excluded, new NotPredicate(new HasPredicate(new ResourceProperty(key, default), default), default));
        }

        return excluded;
    }

    /// <summary>Length of a restricted scope's <see cref="Key"/>: 32 hex digits.</summary>
    public const int KeyLength = 32;

    // What the policies say (ids, filters, hidden names), hashed: a version number can repeat with other content (a policy
    // deleted and another made with its id, a backup restored), and two scopes that read alike are the same.
    private static string KeyOf(IReadOnlyList<AccessRule> rules)
    {
        if (rules.Count == 0)
        {
            return "";
        }

        var text = new StringBuilder();
        foreach (var rule in rules)
        {
            text.Append(rule.Id.ToString(CultureInfo.InvariantCulture)).Append('\u001f').Append(ContentOf(rule)).Append('\u001e');
        }

        return Hash(text.ToString());
    }

    // A policy's filter, hidden names and metric filter (not its id or name). The metric filter only when it has one, so a
    // policy without one keeps the key it had before metric filters (#428): what was read through it stays shown.
    private static string ContentOf(AccessRule rule) =>
        string.Join('\u001f', rule.Hidden.Order(StringComparer.Ordinal).Prepend(rule.Filter?.Trim() ?? ""))
        + (string.IsNullOrWhiteSpace(rule.MetricFilter) ? "" : "\u001d" + rule.MetricFilter.Trim());

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..KeyLength];

    /// <summary>No policy: everything is readable.</summary>
    public static AccessScope Unrestricted { get; } = new([], null, null, NoNames, NoNames, null);

    /// <summary>
    /// A scope that refuses every read with <paramref name="problem"/> (as a policy that no longer parses does): for a
    /// caller whose policies can't be worked out yet, such as a user whose single sign-on groups aren't known. Restricted,
    /// with a <see cref="Key"/> no policy's scope has, so a live tail through it ends when the caller's scope is known.
    /// It is <see cref="IsRefused"/>: it says nothing of what the caller will read, so it never covers another scope (nor
    /// another refused one), and has no <see cref="PolicyKeys"/> to be compared by.
    /// </summary>
    public static AccessScope Refused(string problem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(problem);

        // Its one rule is no policy (id 0) and hides a name no policy can (NUL), so neither its Key nor its PolicyKeys is
        // ever a real scope's.
        return new([new AccessRule(0, problem, null, ["\0refused"])], null, null, NoNames, NoNames, problem) { IsRefused = true };
    }

    /// <summary>Made by <see cref="Refused"/>: what the caller may read isn't known yet, and they read nothing.</summary>
    public bool IsRefused { get; private init; }

    /// <summary>The policies this scope combines, by id; empty when unrestricted.</summary>
    public IReadOnlyList<AccessRule> Rules { get; }

    /// <summary>Whether any policy applies.</summary>
    public bool IsRestricted => Rules.Count > 0;

    /// <summary>The events a caller may read (all when null): every policy's filter, ANDed.</summary>
    public Predicate? EventFilter { get; }

    /// <summary>The same filters parsed for spans.</summary>
    public Predicate? SpanFilter { get; }

    /// <summary>Whether the scope narrows rows (a policy has a filter), not only hides attributes.</summary>
    public bool FiltersRows => EventFilter is not null || Problem is not null;

    /// <summary>
    /// The row filter, when it reads only where something was sent from: <c>@Service</c>, <c>@Environment</c>,
    /// <c>@Resource.&lt;key&gt;</c> and <c>@Timestamp</c>, which profile samples have as events do (so profiles can be read
    /// through it); null when a filter reads anything else, or there is none.
    /// </summary>
    /// <remarks>
    /// Decided by the properties the filter names (<see cref="TqlTree.Properties"/>): a function that reads a column
    /// without naming it would get past this, as <c>hour_of_day</c> and <c>day_of_week</c> read the timestamp (allowed).
    /// A new one reading anything else must be refused here.
    /// </remarks>
    public Predicate? ResourceFilter { get; }

    /// <summary>
    /// The metric data points (<see cref="TqlTarget.Metrics"/>) the policies let through, ANDed; null when they let every
    /// one through, or refuse metrics (<see cref="RefusesSeries"/>). Per policy: its metric filter when it has one
    /// (<see cref="ParseMetricFilter"/>: attributes, <c>@Name</c>, <c>@Service</c>, <c>@Environment</c>,
    /// <c>@Resource.&lt;key&gt;</c>, the time), alone; else its row filter parsed for data points when that reads only
    /// <c>@Service</c>, <c>@Environment</c> and <c>@Resource.&lt;key&gt;</c> (#399: an attribute of an event needn't mean
    /// what a data point's of the same name does, nor <c>@Name</c>). What is fixed for a whole series (ingest derives
    /// service and environment from the resource, which a series is told apart by, with its name and attributes) keeps or
    /// drops whole series, so an increase is never taken between a point it allows and one it doesn't. A metric filter
    /// that reads the time is a <see cref="WholeInterval"/> (#433): it lets through only a gauge at a time it allows, a
    /// delta sum or histogram whose whole interval it allows, and a cumulative point only where it holds whatever the time
    /// (so with its whole series), as each point's value is made of its interval only. A carried-over row filter never
    /// reads the time (<c>@Timestamp</c>, <c>hour_of_day</c>, <c>day_of_week</c>, whatever they name); a new function that
    /// reads a column of its own must be refused there too, and classified by <see cref="IntervalConditions"/>.
    /// </summary>
    public Predicate? SeriesFilter { get; }

    /// <summary>Whether a policy's metric filter reads the time (so <see cref="SeriesFilter"/> has a <see cref="WholeInterval"/>).</summary>
    public bool SeriesReadsTime { get; }

    /// <summary>
    /// Whether metrics are refused (<see cref="AccessNeed.Series"/>): a policy can't be applied (<see cref="Problem"/>),
    /// or one has a row filter that reads more than <c>@Service</c>, <c>@Environment</c> and <c>@Resource.&lt;key&gt;</c>
    /// and no metric filter.
    /// </summary>
    public bool RefusesSeries { get; }

    /// <summary>
    /// The data points left out for the hidden names: no hidden attribute's key at all (<see cref="AttributesAbsent"/>, the
    /// same as <c>not has(key) and typeof(key) = null</c> for each: not a JSON null, nor a value of any type, tested once on
    /// the point's set of keys) and <c>not has(@Resource.key)</c> for each hidden resource
    /// attribute (null when none is hidden). Attributes tell series apart, so a hidden one can't be stripped from what
    /// metrics show (counting a gauge's points or summing each series' last value would tell how many values it has): the series that
    /// carry one aren't read at all. Fixed per series, as <see cref="SeriesFilter"/> is.
    /// </summary>
    public Predicate? HiddenSeries { get; }

    /// <summary>Top-level attribute keys never returned (ordinal: attribute names are case-sensitive).</summary>
    public IReadOnlySet<string> HiddenAttributes { get; }

    /// <summary>Resource attribute keys never returned.</summary>
    public IReadOnlySet<string> HiddenResources { get; }

    /// <summary>Why the scope can't be applied (a policy that no longer parses): then every read is refused.</summary>
    public string? Problem { get; }

    /// <summary>
    /// Identifies what the policies say (their ids, filters and hidden names), in <see cref="KeyLength"/> hex digits: equal
    /// keys are the same scope. Empty when unrestricted. For caches, for telling that a live tail's scope changed, and for
    /// the scope an alert rule's results were read through (with the store's case mapping: <see cref="KeyOn"/>).
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Whether a policy's filter changes case (<c>ci_contains</c>, <c>search</c>, <c>lower()</c>, <c>upper()</c>:
    /// <see cref="EventPredicate.ChangesCase(Predicate)"/>), so what it lets through depends on how the store changes case
    /// (<see cref="IEventQuery.CaseMappingAsync"/>): a letter one store's Unicode data lower-cases and another's doesn't
    /// passes it on one store and not the other.
    /// </summary>
    public bool ChangesCase { get; }

    /// <summary>
    /// <see cref="Key"/> on a store that changes case as <paramref name="store"/> says (#432): for a scope whose filters
    /// <see cref="ChangesCase"/>, the two hashed together (in <see cref="KeyLength"/> hex digits), as the same policies can
    /// let other rows through on another store (one migrated to, or whose Unicode data changed: <see cref="CaseMapping.Key"/>);
    /// else <see cref="Key"/> itself, whatever the store. What is kept of what was read through a scope (an alert rule's
    /// state, groups, history and baselines) is kept under this, so another store starts it afresh as other policies do.
    /// <paramref name="store"/> may be null only when the filters don't change case.
    /// </summary>
    public string KeyOn(CaseMapping? store)
    {
        if (!IsRestricted || !ChangesCase)
        {
            return Key;
        }

        ArgumentNullException.ThrowIfNull(store);
        return Hash(Key + '\u001f' + store.Key);
    }

    /// <summary>The policy ids, ascending.</summary>
    public IEnumerable<int> PolicyIds => Rules.Select(r => r.Id);

    /// <summary>
    /// What each policy says (its filter and hidden names), hashed as <see cref="Key"/> is: a scope with every one of
    /// another's reads no more than that one, whatever became of the policies (edited, deleted, made again) since.
    /// </summary>
    public IEnumerable<string> PolicyKeys => IsRefused ? [] : Rules.Select(r => Hash(ContentOf(r))).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// The scope <paramref name="rules"/> make together (each policy once). A filter that doesn't parse for events and
    /// spans, or a hidden name that isn't one (<see cref="ParseHidden"/>), sets <see cref="Problem"/>.
    /// </summary>
    public static AccessScope Of(IEnumerable<AccessRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var list = rules.DistinctBy(r => r.Id).OrderBy(r => r.Id).ToList();
        if (list.Count == 0)
        {
            return Unrestricted;
        }

        Predicate? events = null;
        Predicate? spans = null;
        var attributes = new HashSet<string>(StringComparer.Ordinal);
        var resources = new HashSet<string>(StringComparer.Ordinal);
        string? problem = null;
        foreach (var rule in list)
        {
            if (!string.IsNullOrWhiteSpace(rule.Filter))
            {
                try
                {
                    events = And(events, ParseFilter(rule.Filter, TqlTarget.Events));
                    spans = And(spans, ParseFilter(rule.Filter, TqlTarget.Spans));
                }
                catch (TqlException)
                {
                    problem ??= Broken(rule);
                }
            }

            if (!string.IsNullOrWhiteSpace(rule.MetricFilter))
            {
                try
                {
                    _ = ParseMetricFilter(rule.MetricFilter);
                }
                catch (TqlException)
                {
                    problem ??= Broken(rule);
                }
            }

            foreach (var name in rule.Hidden)
            {
                if (ParseHidden(name).Name is { } h)
                {
                    (h.Resource ? resources : attributes).Add(h.Key);
                }
                else
                {
                    problem ??= Broken(rule);
                }
            }
        }

        return new AccessScope(list, events, spans, attributes.ToFrozenSet(StringComparer.Ordinal), resources.ToFrozenSet(StringComparer.Ordinal), problem);
    }

    // What the caller is told: not the policy's filter or why it fails (Admins see that on the policy).
    private static string Broken(AccessRule rule) =>
        $"The access policy '{rule.Name}' can't be applied, so nothing can be read for now: an Admin must fix it.";

    /// <summary>
    /// A policy filter as TQL, for <paramref name="target"/>: a plain filter, without computed fields (their definitions
    /// can change without the policy changing) or dashboard variables; without <c>now()</c> (what was read through the
    /// policy and kept, such as an alert rule's groups and history, is told by what the policy says: it must stay readable
    /// as time passes); and without regular expressions the stores and live tail may decide differently
    /// (<see cref="TqlRegex.Matcher.DependsOnUnicodeTables"/>).
    /// </summary>
    /// <exception cref="TqlException">It doesn't parse.</exception>
    public static Predicate ParseFilter(string text, TqlTarget target)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (TqlParser.IsAggregate(text) || TqlParser.IsMetric(text))
        {
            throw new TqlException("An access policy's filter is a condition, not a select, piped or metric query.", new TextSpan(0, text.Length));
        }

        // lower(), upper() and ci comparisons are fine beyond ASCII too: live tail folds case as its store does (CaseMapping).
        var filter = TqlParser.Parse(text, target);
        foreach (var node in filter.Nodes())
        {
            if (node is NowLiteral)
            {
                throw new TqlException("An access policy's filter can't use now(): what it lets through would change with time.", node.Span);
            }

            var pattern = node switch
            {
                TextMatch { Operator: TextMatchOperator.Matches } match => match.Pattern,
                FunctionCall { Function: TqlFunction.Extract, Arguments: [_, StringLiteral extracted, ..] } => extracted,
                _ => null,
            };
            if (pattern is not null && TqlRegex.Compile(pattern.Value).DependsOnUnicodeTables)
            {
                throw new TqlException(
                    "An access policy's regular expression can't use \\p{...}, or (?i) with characters other than ASCII: the stores and live tail can read them differently.",
                    pattern.Span);
            }
        }

        return filter;
    }

    /// <summary>
    /// The attributes (of events, and of spans' exception events) an error's fingerprint (<c>@ErrorGroup</c>) is made from,
    /// and its group's title, type and culprit.
    /// </summary>
    public static readonly IReadOnlyList<string> ErrorGroupSources = ["exception.type", "exception.message", "exception.stacktrace"];

    /// <summary>
    /// Whether <c>@ErrorGroup</c> is hidden too: an attribute it is made from is, and equal fingerprints would tell equal
    /// values (or a guessed one).
    /// </summary>
    public bool HidesErrorGroup => HiddenAttributes.Count > 0 && ErrorGroupSources.Any(HiddenAttributes.Contains);

    private const string BuiltInsCantBeHidden = "Built-in properties can't be hidden; hide attributes or resource attributes.";

    // Resource attributes ingest copies to a built-in property (which can't be hidden), so hiding them would hide nothing.
    private static readonly FrozenDictionary<string, string> BuiltInCopies = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["service.name"] = "@Service",
        ["deployment.environment.name"] = "@Environment",
        ["deployment.environment"] = "@Environment",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// A hidden name as TQL writes it: one attribute (<c>Email</c>, <c>`user.email`</c>: a whole top-level attribute,
    /// with whatever it holds) or a resource attribute (<c>@Resource.host.name</c>); else the error.
    /// </summary>
    public static ((bool Resource, string Key)? Name, string? Error) ParseHidden(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (null, "Enter an attribute name.");
        }

        // Said before parsing: a condition on one (@Timestamp = 'x') would fail on its value, not on what it names.
        if (name.TrimStart().StartsWith('@') && !name.TrimStart().StartsWith("@Resource.", StringComparison.OrdinalIgnoreCase))
        {
            return (null, BuiltInsCantBeHidden);
        }

        Property property;
        try
        {
            // The property of a condition the dashboards' ad-hoc filters parse: one property, never a value or query.
            property = ((Comparison)TqlParser.ParseFilterCondition(name.Trim(), "=", "x")).Property;
        }
        catch (Exception ex) when (ex is TqlException or InvalidCastException)
        {
            return (null, ex is TqlException tql ? tql.Message : "Enter one attribute name.");
        }

        return property switch
        {
            AttributeProperty { Path: [var key] } => ((false, key), null),
            AttributeProperty a => (null,
                $"Hide a whole attribute: {TqlNames.Quote(a.Path[0])} (all of it), or quote a name with dots in it ({TqlNames.Quote(string.Join('.', a.Path))})."),
            ResourceProperty r when BuiltInCopies.TryGetValue(r.Key, out var copy) => (null,
                $"{r} is also copied to {copy}, a built-in property, which can't be hidden; filter rows on {copy} instead."),
            ResourceProperty r => ((true, r.Key), null),
            BuiltInProperty => (null, BuiltInsCantBeHidden),
            _ => (null, "Hide an attribute (Email, `user.email`) or a resource attribute (@Resource.host.name), not an expression or computed field."),
        };
    }

    /// <summary><paramref name="filter"/> narrowed to the events the scope allows (the scope's filter first).</summary>
    public Predicate? RestrictEvents(Predicate? filter) => And(EventFilter, filter);

    /// <summary><paramref name="filter"/> narrowed to the spans the scope allows.</summary>
    public Predicate? RestrictSpans(Predicate? filter) => And(SpanFilter, filter);

    /// <summary>
    /// <paramref name="filter"/> (on metric data points) narrowed to the series the scope allows: its
    /// <see cref="SeriesFilter"/> and <see cref="HiddenSeries"/> first. Only for a scope that permits
    /// <see cref="AccessNeed.Series"/>.
    /// </summary>
    public Predicate? RestrictMetrics(Predicate? filter)
    {
        if (!Permits(AccessNeed.Series, []))
        {
            throw new AccessDeniedException(Problem ?? DeniedMessage);
        }

        return And(And(SeriesFilter, HiddenSeries), filter);
    }

    /// <summary>
    /// What <see cref="RestrictMetrics"/> lets through, but with each policy's metric filter tested at a data point's own
    /// time, whatever its interval: the points at times the policies allow. Only to tell
    /// whether a query that found no point the caller may read found none because those points are cumulative
    /// (<see cref="CumulativeRefused"/>): it says nothing of a point but that it is there at an allowed time, and with what
    /// temporality (fixed per series). Never to read what a point holds.
    /// </summary>
    public Predicate? RestrictMetricsAtTheirTime()
    {
        if (!Permits(AccessNeed.Series, []))
        {
            throw new AccessDeniedException(Problem ?? DeniedMessage);
        }

        return And(_seriesAtTheirTime, HiddenSeries);
    }

    /// <summary>
    /// Refuses a query (filter, expression, aggregate or piped query, for events or spans) that reads a hidden attribute or
    /// resource attribute, directly or through a computed field or a piped query's field, with a <see cref="TqlException"/>
    /// pointing at it. Treating it as missing instead would still let the query tell values apart (through
    /// <c>has()</c>, a comparison's result, a group, an order), so it is never run.
    /// </summary>
    public void CheckReads(TqlNode? node)
    {
        if (node is null || (HiddenAttributes.Count == 0 && HiddenResources.Count == 0))
        {
            return;
        }

        foreach (var read in node.Properties())
        {
            var hidden = read.Property switch
            {
                AttributeProperty { Path: [var key, ..] } when HiddenAttributes.Contains(key) => TqlNames.Name(key),
                ResourceProperty r when HiddenResources.Contains(r.Key) => r.ToString(),
                BuiltInProperty { Field: BuiltIn.ErrorGroup } b when HidesErrorGroup => b.ToString(),
                _ => null,
            };
            if (hidden is not null)
            {
                throw new TqlException(
                    read.Via is { } via
                        ? $"{via} reads {hidden}, which an access policy hides from you."
                        : $"{hidden} is hidden from you by an access policy.",
                    read.At);
            }
        }
    }

    /// <summary>Whether <paramref name="name"/> (an attribute path's first key) is hidden.</summary>
    public bool HidesAttribute(string name) => HiddenAttributes.Contains(name);

    /// <summary>
    /// Refuses (<see cref="AccessDeniedException"/>) what the scope can't be applied to: anything when a policy is
    /// broken (<see cref="Problem"/>); <see cref="AccessNeed.Unfiltered"/> data when rows are filtered;
    /// <see cref="AccessNeed.Resources"/> data when rows are filtered other than by where they were sent from
    /// (<see cref="ResourceFilter"/> is null); <see cref="AccessNeed.Series"/> data when a policy filters rows other than by
    /// what is fixed per series and has no metric filter (<see cref="RefusesSeries"/>); <see cref="AccessNeed.Unrestricted"/>
    /// data when any policy applies.
    /// </summary>
    public void Demand(AccessNeed need) => Demand(need, []);

    /// <summary>
    /// <see cref="Demand(AccessNeed)"/>, and refuses data made from <paramref name="sources"/> (attributes, as their first
    /// key) when the scope hides one of them: what such data shows can't be stripped of it.
    /// </summary>
    public void Demand(AccessNeed need, IEnumerable<string> sources)
    {
        if (!Permits(need, sources))
        {
            throw new AccessDeniedException(Problem ?? DeniedMessage);
        }
    }

    /// <summary>
    /// Whether <see cref="Demand(AccessNeed, IEnumerable{string})"/> lets the read through: for telling the caller what is
    /// refused to them before they ask.
    /// </summary>
    public bool Permits(AccessNeed need, IEnumerable<string> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return Problem is null
            && !(need == AccessNeed.Unfiltered && FiltersRows)
            && !(need == AccessNeed.Resources && FiltersRows && ResourceFilter is null)
            && !(need == AccessNeed.Series && RefusesSeries)
            && !(need == AccessNeed.Unrestricted && IsRestricted)
            && !(HiddenAttributes.Count > 0 && sources.Any(HiddenAttributes.Contains));
    }

    /// <summary>What a refused read says.</summary>
    public const string DeniedMessage = "This isn't available to you: an access policy limits what you can read.";

    /// <summary>Whether the scope lets the caller read <paramref name="e"/> (rows only; see <see cref="Strip(LogEvent)"/>).</summary>
    /// <param name="caseMapping">How the store changes case, when the filter does (<see cref="EventPredicate.ChangesCase(Predicate)"/>).</param>
    public bool Allows(LogEvent e, CaseMapping? caseMapping = null)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (Problem is not null)
        {
            return false;
        }

        if (EventFilter is null)
        {
            return true;
        }

        var matcher = _matcher ??= EventPredicate.CompileStrict(EventFilter, caseMapping);
        return matcher(e);
    }

    /// <summary>
    /// The event without its hidden attributes and resource attributes, nor its error group when that is hidden
    /// (<see cref="HidesErrorGroup"/>); the same instance when it has none.
    /// </summary>
    public LogEvent Strip(LogEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var attributes = Without(e.Attributes, HiddenAttributes);
        var resource = Without(e.Resource, HiddenResources);
        var group = HidesErrorGroup ? null : e.ErrorGroup;
        return attributes is null && resource is null && group == e.ErrorGroup
            ? e
            : e with { Attributes = attributes ?? e.Attributes, Resource = resource ?? e.Resource, ErrorGroup = group };
    }

    /// <summary>The events without their hidden attributes (the same list when nothing is hidden).</summary>
    public IReadOnlyList<LogEvent> Strip(IReadOnlyList<LogEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return HiddenAttributes.Count == 0 && HiddenResources.Count == 0 ? events : [.. events.Select(Strip)];
    }

    /// <summary>
    /// The span without its hidden attributes (also those of its events and links, which share the attribute namespace)
    /// and resource attributes, nor its error group when that is hidden.
    /// </summary>
    public Span Strip(Span span)
    {
        ArgumentNullException.ThrowIfNull(span);
        if (HiddenAttributes.Count == 0 && HiddenResources.Count == 0)
        {
            return span;
        }

        return span with
        {
            Attributes = Without(span.Attributes, HiddenAttributes) ?? span.Attributes,
            Resource = Without(span.Resource, HiddenResources) ?? span.Resource,
            Events = [.. span.Events.Select(e => Without(e.Attributes, HiddenAttributes) is { } a ? e with { Attributes = a } : e)],
            ErrorGroup = HidesErrorGroup ? null : span.ErrorGroup,
            Links = [.. span.Links.Select(l => Without(l.Attributes, HiddenAttributes) is { } a ? l with { Attributes = a } : l)],
        };
    }

    /// <summary>The spans without their hidden attributes.</summary>
    public IReadOnlyList<Span> Strip(IReadOnlyList<Span> spans)
    {
        ArgumentNullException.ThrowIfNull(spans);
        return HiddenAttributes.Count == 0 && HiddenResources.Count == 0 ? spans : [.. spans.Select(Strip)];
    }

    /// <summary>A property catalog (autocomplete) without the hidden names and their values.</summary>
    public PropertyCatalog Strip(PropertyCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return HiddenAttributes.Count == 0 && HiddenResources.Count == 0 ? catalog : catalog with
        {
            Attributes = [.. catalog.Attributes.Where(a => a.Path.Count == 0 || !HiddenAttributes.Contains(a.Path[0]))],
            Resource = [.. catalog.Resource.Where(r => !HiddenResources.Contains(r.Key))],
        };
    }

    // The dictionary without the hidden keys; null when it has none of them (nothing to copy).
    private static Dictionary<string, T>? Without<T>(IReadOnlyDictionary<string, T> values, IReadOnlySet<string> hidden)
    {
        if (hidden.Count == 0 || !values.Keys.Any(hidden.Contains))
        {
            return null;
        }

        var kept = new Dictionary<string, T>(values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (!hidden.Contains(key))
            {
                kept[key] = value;
            }
        }

        return kept;
    }

    private static Predicate? And(Predicate? left, Predicate? right) =>
        left is null ? right : right is null ? left : new AndPredicate(left, right, right.Span);
}

/// <summary>What a read needs of the caller's <see cref="AccessScope"/> (<see cref="AccessScope.Demand"/>).</summary>
public enum AccessNeed
{
    /// <summary>
    /// Reads the scope narrows itself (events, spans, the service map, error groups): refused only when a policy is
    /// broken, or hides an attribute the read is made from (its sources).
    /// </summary>
    Scoped,

    /// <summary>
    /// Data a row filter narrows only by where it was sent from (profiles): refused when the scope filters rows on anything
    /// else (<see cref="AccessScope.ResourceFilter"/> is null).
    /// </summary>
    Resources,

    /// <summary>
    /// Data a row filter narrows only by whole series (metrics): narrowed by <see cref="AccessScope.SeriesFilter"/>, refused
    /// when a policy filters rows on anything but <c>@Service</c>, <c>@Environment</c> and <c>@Resource.&lt;key&gt;</c> and
    /// has no metric filter (<see cref="AccessScope.RefusesSeries"/>).
    /// The series carrying a hidden name are left out (<see cref="AccessScope.HiddenSeries"/>).
    /// </summary>
    Series,

    /// <summary>Data a row filter can't narrow (HTTP checks): refused when the scope filters rows.</summary>
    Unfiltered,

    /// <summary>
    /// Data neither a row filter nor hidden names can be applied to (storage totals and usage: everything stored, less the
    /// metric points the caller can count, would count those of the series a hidden name leaves out): refused when any
    /// policy applies.
    /// </summary>
    Unrestricted,
}

/// <summary>A read the caller's access policy doesn't allow: a 403.</summary>
public class AccessDeniedException(string message) : Exception(message);

/// <summary>
/// A metric query refused because the only points of its metric the caller may see are cumulative ones their metric
/// filter's time condition leaves out (<see cref="AccessScope.CumulativeRefused"/>, #433): a 403 like any other, told
/// apart by type where a read takes it as no data instead (an anomaly rule's older history).
/// </summary>
public sealed class CumulativeRefusedException() : AccessDeniedException(AccessScope.CumulativeRefused);
