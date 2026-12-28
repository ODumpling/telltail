using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Access policies listing single sign-on and directory groups (#363): they apply to users by the groups stored at their
/// last sign-in (the provider tests store them), in every read that resolves a user's scope.
/// </summary>
public sealed partial class AccessControlTests
{
    private static object Contractors(params string[] groups) => new
    {
        name = "Contractors",
        filter = "Tenant = 'a'",
        hiddenAttributes = new[] { "Email" },
        groups = groups.Length == 0 ? ["contractors"] : groups,
    };

    [Theory]
    [InlineData("contractors", "contractors", true)]
    [InlineData("Contractors", "contractors", false)]
    [InlineData("cn=ops,ou=groups,dc=corp,dc=example,dc=com", "CN=Ops, OU=Groups, DC=corp, DC=example, DC=com", true)]
    [InlineData("ops", "CN=Ops,OU=Groups,DC=corp,DC=example,DC=com", true)]
    [InlineData("groups", "CN=Ops,OU=Groups,DC=corp,DC=example,DC=com", false)]
    [InlineData("CN=Ops,OU=Groups,DC=corp,DC=example,DC=com", "ops", false)]
    [InlineData("s-1-5-21-1-2-3-1107", "S-1-5-21-1-2-3-1107", true)]
    [InlineData("S-1-5-21-1-2-3-1107", "S-1-5-21-1-2-3-11070", false)]
    [InlineData(" contractors ", "contractors", false)]
    [InlineData(@"CORP\Contractors", @"corp\contractors", true)]
    [InlineData(@"CORP\Contractors", @"CORP\Contractors2", false)]
    public void A_listed_group_names_a_stored_one_by_value_dn_group_name_or_sid(string listed, string stored, bool matches)
    {
        Assert.Equal(matches, PolicyGroups.Matches(listed, stored));
        Assert.Equal(matches, new PolicyGroups.Listed([listed, "unrelated", "CN=Other,DC=corp", "S-1-5-21-9-9-9-1"]).Names(stored));
    }

    [Fact]
    public void A_windows_group_listed_by_name_matches_its_sid_and_the_very_name_a_single_sign_on_records()
    {
        // As saved (#403): the SID looked up, the name beside it.
        const string Sid = "S-1-5-21-1-2-3-1107";
        var policy = new AccessPolicy { Id = 1, Name = "Contractors", Filter = "Tenant = 'a'", Groups = [Sid], GroupNames = new() { [Sid] = @"CORP\Contractors" } };

        // A Windows sign-in records the SID; an identity provider sending domain-qualified names, the name.
        Assert.True(AccessPolicyService.ScopeForUser([policy], "u", Role.Viewer, [Sid.ToLowerInvariant()]).IsRestricted);
        Assert.True(AccessPolicyService.ScopeForUser([policy], "u", Role.Viewer, [@"CORP\Contractors"]).IsRestricted);
        // Ignoring case, as Windows names are: a name typed in other case than the identity provider sends still matches.
        Assert.True(AccessPolicyService.ScopeForUser([policy], "u", Role.Viewer, [@"corp\contractors"]).IsRestricted);
        Assert.False(AccessPolicyService.ScopeForUser([policy], "u", Role.Viewer, [@"CORP\Contractors2", @"OTHER\Contractors", "S-1-5-21-1-2-3-1108"]).IsRestricted);

        // Of more groups than are kept, both are kept first.
        var sent = Enumerable.Range(0, TellTailUser.MaxGroups).Select(i => $"g{i}").Append(@"CORP\Contractors").Append(Sid).ToList();
        var kept = PolicyGroups.Cap(sent, [.. policy.MatchedGroups()], out _);
        Assert.Contains(@"CORP\Contractors", kept);
        Assert.Contains(Sid, kept);
    }

    [Fact]
    public async Task Policy_groups_are_validated_and_their_changes_audited()
    {
        // Without Windows sign-in nothing looks a DOMAIN\Group name up (#403); other values with a \ are never groups.
        await AssertInvalidAsync(new { name = "x", groups = new[] { @"CORP\Contractors" } }, "groups", "looked up only with Windows sign-in on");
        await AssertInvalidAsync(new { name = "x", groups = new[] { @"CORP\Ops\EU" } }, "groups", "one \\, with the domain before it");
        await AssertInvalidAsync(new { name = "x", groups = new[] { @"\Ops" } }, "groups", "DOMAIN\\Group name");
        await AssertInvalidAsync(new { name = "x", groups = new[] { " " } }, "groups", "1–512");
        await AssertInvalidAsync(new { name = "x", groups = new[] { new string('g', 513) } }, "groups", "1–512");
        await AssertInvalidAsync(new { name = "x", groups = new[] { "a\nb" } }, "groups", "control characters");
        await AssertInvalidAsync(new { name = "x", groups = Enumerable.Range(0, 101).Select(i => $"g{i}").ToArray() }, "groups", "at most 100");

        var id = await PolicyAsync(new { name = "Groups", groups = new[] { " contractors ", "contractors", @"CN=Smith\, Ops,DC=corp", "S-1-5-21-1-2-3-1107" } });
        var policy = await _admin.GetFromJsonAsync<AccessPolicyEndpoints.AccessPolicyDto>($"/api/access-policies/{id}", Ct);
        Assert.Equal(["contractors", @"CN=Smith\, Ops,DC=corp", "S-1-5-21-1-2-3-1107"], policy!.Groups);

        (await _admin.PutAsJsonAsync($"/api/access-policies/{id}", new { name = "Groups", groups = new[] { "contractors", "auditors" } }, Ct)).EnsureSuccessStatusCode();
        var entries = (await _admin.GetFromJsonAsync<JsonElement>("/api/audit?action=access_policy", Ct)).GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("details").GetString()).ToList();
        Assert.Equal("Added groups: auditors; Removed groups: CN=Smith\\, Ops,DC=corp, S-1-5-21-1-2-3-1107", entries[0]);
        Assert.Equal("No filter; metric filter: none; hidden: (none); roles: (none); groups: 3; users: 0; API keys: 0", entries[1]);

        // Long lists of names stay within their share of the entry, so the counts after them are kept.
        var dns = Enumerable.Range(0, 100).Select(i => $"CN=Group {i:D3},OU={new string('o', 400)},DC=corp").ToArray();
        (await _admin.PutAsJsonAsync($"/api/access-policies/{id}", new { name = "Groups", groups = dns, userIds = new[] { await CreateUserAsync("vic", Role.Viewer) } }, Ct)).EnsureSuccessStatusCode();
        var details = (await _admin.GetFromJsonAsync<JsonElement>("/api/audit?action=access_policy", Ct)).GetProperty("entries")[0].GetProperty("details").GetString()!;
        Assert.Contains("(99 more)", details);
        Assert.EndsWith("Removed groups: contractors, auditors; Added 1 users", details);
    }

    [Fact]
    public async Task A_policy_listing_groups_applies_to_users_by_the_groups_of_their_last_sign_in_in_every_session()
    {
        await SeedAsync();
        await PolicyAsync(Contractors("CN=Contractors,OU=Groups,DC=corp,DC=example,DC=com"));
        var vic = await CreateUserAsync("vic", Role.Viewer);
        var eve = await CreateUserAsync("eve", Role.Viewer);
        await StoreGroupsAsync(_server, vic, "contractors", "cn=contractors, ou=groups, dc=corp, dc=example, dc=com");
        await StoreGroupsAsync(_server, eve, "staff");
        var vicClient = await SignInAsync("vic");
        var token = (await (await vicClient.PostAsJsonAsync("/api/auth/tokens", new { name = "cli", expiresInDays = 1 }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct))
            .GetProperty("token").GetString()!;
        var vicToken = Bearer(token);

        Assert.Equal(["page viewed", "order placed"], Messages(await EventsAsync(vicClient)));
        Assert.Equal(2, (await EventsAsync(vicToken)).Count);
        Assert.All(await EventsAsync(vicToken), e => Assert.False(e.GetProperty("attributes").TryGetProperty("Email", out _)));
        Assert.Equal(4, (await EventsAsync(await SignInAsync("eve"))).Count);
        var (_, access) = await SignInWithAnswerAsync("vic");
        Assert.Equal(["Contractors"], access.GetProperty("policies").EnumerateArray().Select(p => p.GetString()));

        // Their next sign-in finds them in no listed group: their session and token read everything at once.
        await StoreGroupsAsync(_server, vic, "staff");
        Assert.Equal(4, (await EventsAsync(vicClient)).Count);
        Assert.Equal(4, (await EventsAsync(vicToken)).Count);

        // An Admin in a listed group is never restricted.
        await StoreGroupsAsync(_server, await AdminIdAsync(), "contractors");
        Assert.Equal(4, (await EventsAsync(_admin)).Count);
    }

    [Fact]
    public async Task An_alert_rule_reads_through_the_groups_its_user_last_signed_in_with()
    {
        await SeedAsync();
        await PolicyAsync(Contractors());
        var ed = await CreateUserAsync("ed", Role.Editor);
        await StoreGroupsAsync(_server, ed, "contractors");
        var runner = _server.Services.GetRequiredService<AlertRunner>();
        var rule = await CreateAlertAsync(
            await SignInAsync("ed"),
            new { title = "Api", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() });

        await runner.EvaluateAsync(rule, T0.AddSeconds(30), Ct);
        Assert.Equal(1, (await AlertStateAsync(_admin, rule)).GetProperty("lastValue").GetDouble());

        await StoreGroupsAsync(_server, ed);
        await runner.EvaluateAsync(rule, T0.AddSeconds(50), Ct);
        Assert.Equal(2, (await AlertStateAsync(_admin, rule)).GetProperty("lastValue").GetDouble());
    }

    [Fact]
    public async Task A_live_tail_stream_ends_once_a_sign_in_stores_groups_that_put_its_user_under_a_policy()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["LiveTail:RecheckInterval"] = "00:00:00.300" });
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/access-policies", Contractors(), Ct)).EnsureSuccessStatusCode();
        await using var hub = LiveTailTests.Hub(server, await server.SignInCookieAsync(Role.Viewer, "tailer"));
        await hub.StartAsync(Ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        _ = await LiveTailTests.TailAsync(hub, Ct);

        var id = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "tailer").Id;
        await StoreGroupsAsync(server, id, "contractors");

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task While_a_policy_lists_groups_users_whose_groups_arent_known_must_sign_in_again()
    {
        await SeedAsync();
        var sso = await CreateUserAsync("sso", Role.Editor);
        await CreateUserAsync("local", Role.Viewer);
        await StoreGroupsAsync(_server, sso, recorded: false);
        await StoreGroupsAsync(_server, await AdminIdAsync(), recorded: false);
        var ssoClient = await SignInAsync("sso");
        var runner = _server.Services.GetRequiredService<AlertRunner>();
        var rule = await CreateAlertAsync(
            ssoClient,
            new { title = "Api", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() });

        // No policy lists groups: nothing to know.
        Assert.Equal(4, (await EventsAsync(ssoClient)).Count);

        await PolicyAsync(Contractors());
        var refused = await ssoClient.GetAsync($"/api/events?{Range}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(PolicyGroups.SignInAgain, (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        await runner.EvaluateAsync(rule, T0.AddSeconds(30), Ct);
        Assert.Equal(PolicyGroups.SignInAgain, (await AlertStateAsync(_admin, rule)).GetProperty("lastError").GetString());

        // A user with no single sign-on has no groups; an Admin is never restricted.
        Assert.Equal(4, (await EventsAsync(await SignInAsync("local"))).Count);
        Assert.Equal(4, (await EventsAsync(_admin)).Count);

        // Signed in again, in no listed group.
        await StoreGroupsAsync(_server, sso);
        Assert.Equal(4, (await EventsAsync(ssoClient)).Count);
        await runner.EvaluateAsync(rule, T0.AddSeconds(50), Ct);
        var state = await AlertStateAsync(_admin, rule);
        Assert.Equal((2d, JsonValueKind.Null), (state.GetProperty("lastValue").GetDouble(), state.GetProperty("lastError").ValueKind));
    }

    [Fact]
    public async Task Users_whose_groups_arent_known_never_see_each_others_rules()
    {
        var a = await CreateUserAsync("ann", Role.Editor);
        var b = await CreateUserAsync("ben", Role.Editor);
        var ann = await SignInAsync("ann");
        var bens = await CreateAlertAsync(
            await SignInAsync("ben"),
            new { title = "Ben's", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() });
        Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync($"/api/alerts/{bens}", Ct)).StatusCode);

        // Both must sign in again: what either will read once known isn't, so neither sees (or changes) the other's rules.
        await StoreGroupsAsync(_server, a, recorded: false);
        await StoreGroupsAsync(_server, b, recorded: false);
        await PolicyAsync(Contractors());

        // A refused scope can't read rules at all, so each request is refused outright.
        Assert.Equal(HttpStatusCode.Forbidden, (await ann.GetAsync("/api/alerts", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ann.GetAsync($"/api/alerts/{bens}", Ct)).StatusCode);
        Assert.False((await ann.DeleteAsync($"/api/alerts/{bens}", Ct)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync($"/api/alerts/{bens}", Ct)).StatusCode);
    }

    /// <summary>
    /// As a single sign-on of <paramref name="userId"/> stores them: <paramref name="groups"/>, or with
    /// <paramref name="recorded"/> false, an external login whose groups no sign-in has recorded yet (after an upgrade).
    /// </summary>
    private static async Task StoreGroupsAsync(TellTailFactory server, string userId, params string[] groups) =>
        await StoreGroupsAsync(server, userId, recorded: true, groups);

    private static async Task StoreGroupsAsync(TellTailFactory server, string userId, bool recorded, params string[] groups)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == userId, Ct);
        user.Groups = [.. groups];
        user.GroupsUpdatedAt = recorded ? DateTimeOffset.UtcNow : null;
        user.GroupsProvider = recorded ? "OIDC" : null;
        if (!await db.UserLogins.AnyAsync(l => l.UserId == userId, Ct))
        {
            db.UserLogins.Add(new IdentityUserLogin<string> { UserId = userId, LoginProvider = "https://idp.test", ProviderKey = userId, ProviderDisplayName = "Test" });
        }

        await db.SaveChangesAsync(Ct);
    }
}
