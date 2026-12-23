using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Pins;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

public sealed partial class AccessControlTests
{
    private static readonly JsonSerializerOptions PinJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Listing_many_large_pins_under_a_row_filter_tests_each_copy_once_per_scope()
    {
        // #362: a few thousand pins of large events, half of them tenant a's.
        const int Count = 3000;
        var bulk = new string('x', 8 * 1024);
        var pinnedAt = T0.AddDays(1);
        var ids = new List<Guid>(Count);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            for (var i = 0; i < Count; i++)
            {
                var id = Guid.CreateVersion7(T0.AddSeconds(i));
                ids.Add(id);
                db.PinnedEvents.Add(Pin(id, i % 2 == 0 ? "a" : "b", $"event {i}", bulk, pinnedAt.AddSeconds(i)));
            }

            await db.SaveChangesAsync(Ct);
        }

        var policy = await PolicyAsync(TenantA());
        var verdicts = _server.Services.GetRequiredService<PinVerdicts>();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        // Cold: every copy read and tested once. Warm: none, the listing reads the summaries only.
        var tested = verdicts.CopiesTested;
        var cold = Stopwatch.StartNew();
        var listed = await PinIdsAsync(viewer);
        cold.Stop();
        Assert.Equal(Count, verdicts.CopiesTested - tested);
        Assert.Equal(ids.Where((_, i) => i % 2 == 0).Order(), listed.Order());

        tested = verdicts.CopiesTested;
        var warm = Stopwatch.StartNew();
        Assert.Equal(listed, await PinIdsAsync(viewer));
        warm.Stop();
        Assert.Equal(0, verdicts.CopiesTested - tested);
        TestContext.Current.TestOutputHelper?.WriteLine($"{Count} pins of 8 KiB under a row filter: first list {cold.ElapsedMilliseconds} ms, then {warm.ElapsedMilliseconds} ms");

        // Another user with the same policies: the same scope key, the same verdicts.
        Assert.Equal(listed, await PinIdsAsync(_server.CreateAuthenticatedClient(Role.Viewer, "viewer2")));
        Assert.Equal(0, verdicts.CopiesTested - tested);

        // A new pin: only its copy is tested. A pin made again (unpinned, then pinned with another copy) is another pin.
        var added = Guid.CreateVersion7(T0.AddHours(2));
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            db.PinnedEvents.Add(Pin(added, "a", "added", "", pinnedAt.AddHours(2)));
            await db.PinnedEvents.Where(p => p.EventId == ids[0]).ExecuteDeleteAsync(Ct);
            db.PinnedEvents.Add(Pin(ids[0], "b", "pinned again", "", pinnedAt.AddHours(3)));
            await db.SaveChangesAsync(Ct);
        }

        tested = verdicts.CopiesTested;
        var now = await PinIdsAsync(viewer);
        Assert.Equal(2, verdicts.CopiesTested - tested);
        Assert.Contains(added, now);
        Assert.DoesNotContain(ids[0], now);
        Assert.Equal(listed.Count, now.Count);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/pins/{ids[0]}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/pins/{added}", Ct)).StatusCode);

        // A deleted pin is gone from the listing and from what is remembered.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().PinnedEvents.Where(p => p.EventId == added).ExecuteDeleteAsync(Ct);
        }

        tested = verdicts.CopiesTested;
        Assert.DoesNotContain(added, await PinIdsAsync(viewer));
        Assert.Equal(0, verdicts.CopiesTested - tested);

        // The policy changed: another key, so every copy is tested again, against the new filter.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "Tenant B", filter = "Tenant = 'b'", roles = new[] { Role.Viewer } }, Ct))
            .EnsureSuccessStatusCode();
        tested = verdicts.CopiesTested;
        var tenantB = await PinIdsAsync(viewer);
        Assert.Equal(Count, verdicts.CopiesTested - tested);
        Assert.Equal(ids.Where((_, i) => i % 2 == 1).Append(ids[0]).Order(), tenantB.Order());

        // An unrestricted reader never reads the copies.
        tested = verdicts.CopiesTested;
        Assert.Equal(Count, (await PinIdsAsync(_admin)).Count);
        Assert.Equal(0, verdicts.CopiesTested - tested);
    }

    [Fact]
    public void Pin_verdicts_are_remembered_only_for_a_row_filter_that_decides_from_the_event_alone()
    {
        Assert.True(PinVerdicts.CanRemember(AccessScope.Of([new AccessRule(1, "a", "Tenant = 'a'", [])])));
        Assert.False(PinVerdicts.CanRemember(AccessScope.Unrestricted));
        Assert.False(PinVerdicts.CanRemember(AccessScope.Of([new AccessRule(1, "hide", null, ["Email"])])));
        // A filter with now() isn't a policy's (it doesn't apply: everything is refused), and is never remembered.
        Assert.False(PinVerdicts.CanRemember(AccessScope.Of([new AccessRule(1, "recent", "@Timestamp > now() - 1h", [])])));
    }

    [Fact]
    public void Pin_verdicts_keep_at_most_MaxScopes_scopes_the_least_recently_used_going_first()
    {
        var verdicts = new PinVerdicts();
        var pin = new PinVerdicts.PinKey(Guid.CreateVersion7(), T0);
        var scopes = Enumerable.Range(0, PinVerdicts.MaxScopes + 1)
            .Select(i => AccessScope.Of([new AccessRule(1, "t", $"Tenant = 't{i}'", [])]))
            .ToList();
        for (var i = 0; i < PinVerdicts.MaxScopes; i++)
        {
            verdicts.Set(scopes[i], null, default, new Dictionary<PinVerdicts.PinKey, bool> { [pin] = true });
        }

        Assert.NotEmpty(verdicts.Get(scopes[0], null).Verdicts);
        verdicts.Set(scopes[^1], null, default, new Dictionary<PinVerdicts.PinKey, bool> { [pin] = false });
        Assert.NotEmpty(verdicts.Get(scopes[0], null).Verdicts);
        Assert.Empty(verdicts.Get(scopes[1], null).Verdicts);
        Assert.False(verdicts.Get(scopes[^1], null).Verdicts[pin]);
        // Tested with another case mapping: another verdict.
        Assert.Empty(verdicts.Get(scopes[0], CaseMapping.Embedded).Verdicts);
        verdicts.Clear();
        Assert.Empty(verdicts.Get(scopes[0], null).Verdicts);
    }

    [Fact]
    public void Pin_verdicts_of_a_listing_that_overlapped_a_newer_one_are_added_to_its_own()
    {
        var verdicts = new PinVerdicts();
        var scope = AccessScope.Of([new AccessRule(1, "a", "Tenant = 'a'", [])]);
        var (old, kept, added, deleted) = (Key(), Key(), Key(), Key());
        verdicts.Set(scope, null, default, new Dictionary<PinVerdicts.PinKey, bool> { [old] = true, [deleted] = true });

        // A listing replaces what it started from: the deleted pin's verdict goes.
        var first = verdicts.Get(scope, null);
        var slow = verdicts.Get(scope, null);
        verdicts.Set(scope, null, first, new Dictionary<PinVerdicts.PinKey, bool> { [old] = true, [added] = false });
        Assert.True(verdicts.Get(scope, null).Verdicts.Keys.ToHashSet().SetEquals([old, added]));

        // One that started before it finished doesn't undo it.
        verdicts.Set(scope, null, slow, new Dictionary<PinVerdicts.PinKey, bool> { [old] = true, [kept] = true });
        var now = verdicts.Get(scope, null).Verdicts;
        Assert.True(now.Keys.ToHashSet().SetEquals([old, kept, added]));
        Assert.False(now[added]);

        static PinVerdicts.PinKey Key() => new(Guid.CreateVersion7(), T0);
    }

    private static PinnedEvent Pin(Guid id, string tenant, string message, string bulk, DateTimeOffset pinnedAt)
    {
        var e = new LogEvent
        {
            Id = id,
            Timestamp = T0,
            IngestedAt = T0,
            Level = "Information",
            MessageTemplate = message,
            Message = message,
            TemplateHash = 1,
            Service = "api",
            Attributes = new Dictionary<string, JsonElement>
            {
                ["Tenant"] = JsonSerializer.SerializeToElement(tenant),
                ["Payload"] = JsonSerializer.SerializeToElement(bulk),
            },
        };
        return new PinnedEvent
        {
            EventId = id,
            Timestamp = T0,
            Level = e.Level,
            Summary = message,
            Service = e.Service,
            Event = JsonSerializer.Serialize(e, PinJson),
            PinnedAt = pinnedAt,
        };
    }

    private static async Task<List<Guid>> PinIdsAsync(HttpClient client) =>
        [.. (await client.GetFromJsonAsync<JsonElement>("/api/pins", Ct)).EnumerateArray().Select(p => p.GetProperty("eventId").GetGuid())];
}
