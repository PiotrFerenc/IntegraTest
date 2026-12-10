using System.Net;
using System.Net.Http.Json;
using IntegraTest;

namespace IntegraTest.Tests;

public class FakeAuthTests
{
    private static readonly TestAppBuilder<Program> Base = TestApp.For<Program>()
        .WithFakeAuth().WithInMemoryDatabase<AppDb>().WithHangfire();

    [Fact]
    public async Task Anonymous_gets_401()
    {
        await using var app = await Base.BuildAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync("/me")).StatusCode);
    }

    [Fact]
    public async Task User_is_authenticated_with_name()
    {
        await using var app = await Base.BuildAsync();
        var client = app.CreateClient().AsUser("42", name: "Ala");
        Assert.Equal("Ala", await client.GetStringAsync("/me") is var s ? s.Trim('"') : "");
    }

    [Fact]
    public async Task Roles_control_access()
    {
        await using var app = await Base.BuildAsync();
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await client.AsUser("1").GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.AsUser("1", roles: ["Admin"]).GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.AsAnonymous().GetAsync("/admin")).StatusCode);
    }
}

public class HttpStubTests
{
    private static readonly TestAppBuilder<Program> Base = TestApp.For<Program>().WithInMemoryDatabase<AppDb>().WithHangfire();

    [Fact]
    public async Task Stubs_outgoing_get_and_records_calls()
    {
        await using var app = await Base
            .WithHttpStub(h => h.Get("https://api.rates.test/usd").ReturnsJson(new { rate = 4.2 }))
            .BuildAsync();

        var body = await app.CreateClient().GetStringAsync("/rate");

        Assert.Contains("4.2", body);
        Assert.Single(app.Http.Calls(HttpMethod.Get, "https://api.rates.test/usd"));
    }

    [Fact]
    public async Task Stub_post_status_body_and_last_rule_wins()
    {
        await using var app = await Base
            .WithHttpStub(h => h.Post("https://api.pay.test/*").Returns(HttpStatusCode.BadRequest))
            .WithHttpStub(h => h.Post("https://api.pay.test/charge").Returns(HttpStatusCode.Accepted))
            .BuildAsync();

        var res = await app.CreateClient().PostAsJsonAsync("/pay", new TodoDto("x"));

        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        Assert.Contains("\"x\"", app.Http.Requests.Single().Body);
    }

    [Fact]
    public async Task Failure_and_missing_stub_are_visible()
    {
        await using var app = await Base
            .WithHttpStub(h => h.Get("https://api.rates.test/usd").Fails())
            .BuildAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, (await app.CreateClient().GetAsync("/rate")).StatusCode);

        await using var none = await Base.WithHttpStub(_ => { }).BuildAsync();
        Assert.Equal(HttpStatusCode.InternalServerError, (await none.CreateClient().GetAsync("/rate")).StatusCode);
    }
}
