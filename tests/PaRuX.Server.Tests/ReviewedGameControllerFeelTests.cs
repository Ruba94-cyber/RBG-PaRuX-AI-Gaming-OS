using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedGameControllerFeelTests
{
    [Fact]
    public async Task Owner_creates_updates_and_removes_only_the_selected_override()
    {
        using var sandbox = new Fixture();
        var game = sandbox.Add("Fixture Game", "one");
        var other = sandbox.Add("Other Game", "two");
        var store = sandbox.Store;
        string key = ManualGameSessionService.SessionTitleKey(game), otherKey = ManualGameSessionService.SessionTitleKey(other);
        var sibling = new GamingControllerProfile { LeftDeadzone = 987 };
        Assert.Null(store.Save(otherKey, sibling));
        await using var core = sandbox.Core();
        var firstReview = Reply(await Send(core, game.Id));
        Assert.Null(firstReview.Override);
        Assert.Equal(game.Name, firstReview.GameName);
        var start = new GameControllerFeelDelta(700, 800, 27, true, false, true);
        var create = new ReviewedGameControllerFeelEdit(firstReview.Review, "save", start);
        Assert.Equal(409, (await Send(core, other.Id, create)).Status);
        var created = Reply(await Send(core, game.Id, create));
        Assert.Equal(firstReview.Review, created.Review);
        Assert.True(GameControllerFeelDelta.Same(start.ApplyTo(null), created.Override));
        Assert.Equal(409, (await Send(core, game.Id, create)).Status);

        // A previously stored non-A/B remap survives an exact UI-style delta.
        Assert.Null(store.Save(key, created.Override! with
        {
            ButtonRemap = new() { [0x1000] = 0x2000, [0x2000] = 0x1000, [0x4000] = 0x8000 }
        }));
        var secondReview = Reply(await Send(core, game.Id));
        Assert.Equal((ushort)0x8000, secondReview.Override!.ButtonRemap[0x4000]);
        var update = new ReviewedGameControllerFeelEdit(secondReview.Review, "save", new(1200, 1300, 40, false, true, false));
        var updated = Reply(await Send(core, game.Id, update)).Override!;
        Assert.Single(updated.ButtonRemap);
        Assert.Equal((ushort)0x8000, updated.ButtonRemap[0x4000]);
        Assert.Equal(1200, updated.LeftDeadzone);
        Assert.True(updated.InvertRightY);
        Assert.Equal((ushort)0x8000, new GameControllerProfileStore(sandbox.ProfilePath).Get(key)!.ButtonRemap[0x4000]);

        var thirdReview = Reply(await Send(core, game.Id));
        var remove = new ReviewedGameControllerFeelEdit(thirdReview.Review, "remove", null);
        Assert.Null(Reply(await Send(core, game.Id, remove)).Override);
        Assert.Null(store.Get(key));
        Assert.Equal(409, (await Send(core, game.Id, remove)).Status);
        Assert.True(GameControllerFeelDelta.Same(sibling, store.Get(otherKey)));
    }

    [Theory]
    [InlineData("same-title")]
    [InlineData("same-executable")]
    [InlineData("equivalent-executable")]
    [InlineData("renamed")]
    [InlineData("changed-profile")]
    [InlineData("externally-replaced")]
    [InlineData("expired")]
    [InlineData("other-core")]
    [InlineData("superseded")]
    [InlineData("wrong-game-kind")]
    public async Task Stale_or_ambiguous_saved_game_and_profile_never_consume_more_than_one_write(string scenario)
    {
        using var sandbox = new Fixture();
        var game = sandbox.Add("Fixture Game", "one");
        var key = ManualGameSessionService.SessionTitleKey(game);
        var original = new GamingControllerProfile { LeftDeadzone = 51 };
        Assert.Null(sandbox.Store.Save(key, original));
        var clock = new FixtureClock();
        await using var core = sandbox.Core();
        var service = new ReviewedGameControllerFeelEndpoints(clock);
        var shown = ManualReply(service.Read(Owner(), game.Id, sandbox.Library, sandbox.Store));
        var edit = new ReviewedGameControllerFeelEdit(shown.Review, "save", new(600, 800, 26, true, false, false));
        if (scenario == "same-title") _ = sandbox.Add("fixture-game", "two");
        if (scenario == "same-executable") _ = sandbox.Add("Different", "one", arguments: "--fixture");
        if (scenario == "equivalent-executable")
        {
            // A historical alternate spelling must veto, never grant, the mapping.
            var alias = game with
            {
                Id = Guid.NewGuid().ToString("N"), Name = "Different Legacy Entry",
                ExecutablePath = Path.GetDirectoryName(game.ExecutablePath) + Path.DirectorySeparatorChar
                    + "." + Path.DirectorySeparatorChar + Path.GetFileName(game.ExecutablePath)
            };
            File.WriteAllText(sandbox.LibraryPath, JsonSerializer.Serialize(new { Version = 1, Games = new[] { game, alias } }));
        }
        if (scenario == "renamed") _ = sandbox.Library.Update(game.Id, new("Changed Fixture", game.ExecutablePath));
        if (scenario == "changed-profile") Assert.Null(sandbox.Store.Save(key, original with { LeftDeadzone = 42 }));
        if (scenario == "externally-replaced") Assert.Null(new GameControllerProfileStore(sandbox.ProfilePath)
            .Save(key, original with { LeftDeadzone = 43 }));
        if (scenario == "expired") clock.Advance();
        if (scenario == "other-core")
        {
            Assert.Equal(409, Status(new ReviewedGameControllerFeelEndpoints(clock)
                .Apply(Owner(), game.Id, edit, sandbox.Library, sandbox.Store)));
            return;
        }
        if (scenario == "superseded") Assert.Equal(200, Status(service.Read(Owner(), game.Id, sandbox.Library, sandbox.Store)));
        if (scenario == "wrong-game-kind")
        {
            var app = sandbox.Add("Utility", "utility", kind: ManualEntryKinds.Application);
            Assert.Equal(404, (await Send(core, app.Id)).Status);
            Assert.Equal(409, (await Send(core, app.Id, edit)).Status);
            return;
        }

        Assert.Equal(scenario == "externally-replaced" ? 503 : 409,
            Status(service.Apply(Owner(), game.Id, edit, sandbox.Library, sandbox.Store)));
        Assert.Equal(409, Status(service.Apply(Owner(), game.Id, edit, sandbox.Library, sandbox.Store)));
        Assert.Equal(scenario switch { "changed-profile" => 42, "externally-replaced" => 43, _ => 51 },
            new GameControllerProfileStore(sandbox.ProfilePath).Get(key)!.LeftDeadzone);
    }

    [Fact]
    public async Task Ordinary_owner_gate_and_complex_a_b_mapping_are_exact_and_private()
    {
        using var sandbox = new Fixture();
        var game = sandbox.Add("Fixture Game", "one");
        var key = ManualGameSessionService.SessionTitleKey(game);
        Assert.Null(sandbox.Store.Save(key, new GamingControllerProfile { ButtonRemap = new() { [0x4000] = 0x1000 } }));
        await using var core = sandbox.Core();
        foreach (var actor in new[] { "browser", "device:fixture", "api-key" })
        {
            Assert.Equal(403, (await Send(core, game.Id, actor: actor)).Status);
            Assert.Equal(403, (await Send(core, game.Id, new(Guid.NewGuid().ToString("N"), "remove", null), actor)).Status);
        }
        var reviewed = await Send(core, game.Id);
        Assert.DoesNotContain(game.ExecutablePath, reviewed.Body);
        Assert.DoesNotContain(key, reviewed.Body, StringComparison.Ordinal);
        var before = Reply(reviewed);
        Assert.Null(GameControllerFeelDelta.ReadSimpleSwap(before.Override!));
        var conflict = new ReviewedGameControllerFeelEdit(before.Review, "save", new(600, 800, 26, true, false, true));
        Assert.Equal(400, (await Send(core, game.Id, conflict)).Status);
        Assert.Equal(409, (await Send(core, game.Id, conflict)).Status);
        var next = Reply(await Send(core, game.Id));
        var keep = new ReviewedGameControllerFeelEdit(next.Review, "save", new(600, 800, 26, true, false, null));
        Assert.Equal((ushort)0x1000, Reply(await Send(core, game.Id, keep)).Override!.ButtonRemap[0x4000]);
    }

    [Fact]
    public async Task Edit_wire_refuses_duplicate_extra_and_oversized_data_without_writing()
    {
        using var sandbox = new Fixture();
        var game = sandbox.Add("Fixture Game", "one");
        await using var core = sandbox.Core();
        var nonce = Reply(await Send(core, game.Id)).Review;
        var valid = JsonSerializer.Serialize(new ReviewedGameControllerFeelEdit(nonce, "save", new(100, 200, 20, true, false, false)), Wire);
        foreach (string malformed in new[]
        {
            valid.Insert(1, """ "action":"remove","""),
            valid.Insert(1, """ "path":"fixture","""),
            valid.PadRight(1025)
        })
            Assert.Equal(400, (await Send(core, game.Id, raw: malformed)).Status);
        Assert.Equal(0, sandbox.Store.Count);
        Assert.Equal(200, (await Send(core, game.Id, raw: valid)).Status);
        Assert.Equal(1, sandbox.Store.Count);
    }

    private static DefaultHttpContext Owner(string actor = "desktop")
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Items["PaRuXOwner"] = actor;
        return ctx;
    }

    private static int Status(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode!.Value;
    private static ReviewedGameControllerFeel ManualReply(IResult result) =>
        Assert.IsType<ReviewedGameControllerFeel>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);

    private static async Task<(int Status, string Body)> Send(WebApplication core, string id,
        ReviewedGameControllerFeelEdit? edit = null, string actor = "desktop", string? raw = null)
    {
        string method = edit is null && raw is null ? "GET" : "PATCH";
        var route = ((IEndpointRouteBuilder)core).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == ReviewedGameControllerFeelEndpoints.Route
                && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
        Assert.NotNull(route.Metadata.GetMetadata<PaRuX.Server.Gateway.DesktopOwnerOnlyMarker>());
        var ctx = Owner(actor);
        ctx.RequestServices = core.Services;
        ctx.Request.Method = method;
        ctx.Request.Path = ReviewedGameControllerFeel.PathFor(id);
        ctx.Request.RouteValues["id"] = id;
        ctx.SetEndpoint(route);
        await using var body = new MemoryStream();
        await using var request = new MemoryStream(raw is not null ? Encoding.UTF8.GetBytes(raw)
            : edit is null ? [] : JsonSerializer.SerializeToUtf8Bytes(edit, Wire));
        if (method == "PATCH")
        {
            ctx.Request.ContentType = "application/json";
            ctx.Request.ContentLength = request.Length;
        }
        ctx.Request.Body = request;
        ctx.Response.Body = body;
        await route.RequestDelegate!(ctx);
        if (actor == "desktop") Assert.Equal("no-store", ctx.Response.Headers.CacheControl.ToString());
        return (ctx.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static ReviewedGameControllerFeel Reply((int Status, string Body) result)
    {
        Assert.Equal(200, result.Status);
        return JsonSerializer.Deserialize<ReviewedGameControllerFeel>(result.Body, Wire)!;
    }

    private sealed class FixtureClock : TimeProvider
    {
        private long _time = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _time;
        internal void Advance() => _time += TimeSpan.FromMinutes(3).Ticks;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-game-feel-");
        internal string LibraryPath => Path.Combine(_root.FullName, "library.json");
        internal string ProfilePath => Path.Combine(_root.FullName, "profiles.json");
        internal ManualGameLibrary Library { get; }
        internal GameControllerProfileStore Store { get; }
        internal Fixture()
        {
            Library = new(LibraryPath);
            Store = new(ProfilePath);
        }
        internal ManualGameDto Add(string name, string file, string arguments = "", string kind = ManualEntryKinds.Game)
        {
            string path = Path.Combine(_root.FullName, file + ".exe");
            if (!File.Exists(path)) File.WriteAllBytes(path, [1]);
            return Library.Add(new(name, path, Arguments: arguments, Kind: kind));
        }
        internal WebApplication Core()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton(Library);
            builder.Services.AddSingleton(Store);
            var app = builder.Build();
            ReviewedGameControllerFeelEndpoints.Map(app);
            return app;
        }
        public void Dispose() => _root.Delete(recursive: true);
    }
}
