using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.MsSql;
using Xunit;

public class AppFixture : IAsyncLifetime
{
    readonly MsSqlContainer sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    public WebApplicationFactory<Program> App = null!;
    public async Task InitializeAsync()
    {
        await sql.StartAsync();
        App = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ConnectionStrings:Default", sql.GetConnectionString())
            .UseSetting("DemoPassword", "Demo123!").UseSetting("AuthLimit", "1000"));
    }
    public async Task DisposeAsync() { await App.DisposeAsync(); await sql.DisposeAsync(); }
}

public class ApiTests(AppFixture f) : IClassFixture<AppFixture>
{
    async Task<HttpClient> As(string email, string path = "login")
    {
        var c = f.App.CreateClient();
        (await c.PostAsJsonAsync("/api/" + path, new { email, password = "Demo123!" })).EnsureSuccessStatusCode();
        return c;
    }

    [Fact]
    public async Task PermissionsAndNotifications()
    {
        var owner = await As($"{Guid.NewGuid():N}@test.za", "register");
        var other = await As($"{Guid.NewGuid():N}@test.za", "register");
        var form = new MultipartFormDataContent
        {
            { new StringContent("Pothole"), "category" }, { new StringContent("Large pothole in the road"), "description" },
            { new StringContent("-26.2"), "lat" }, { new StringContent("28.04"), "lng" }
        };
        (await owner.PostAsync("/api/reports", form)).EnsureSuccessStatusCode();
        var id = (await owner.GetFromJsonAsync<JsonElement>("/api/reports"))[0].GetProperty("id").GetInt32();
        Assert.Equal(0, (await other.GetFromJsonAsync<JsonElement>("/api/reports")).GetArrayLength());

        var move = new { status = "Acknowledged", note = "Logged" };
        var url = $"/api/reports/{id}/status";
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(url, move)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await As("water@demo.za")).PostAsJsonAsync(url, move)).StatusCode);
        (await (await As("roads@demo.za")).PostAsJsonAsync(url, move)).EnsureSuccessStatusCode();
        Assert.Equal(1, (await owner.GetFromJsonAsync<JsonElement>("/api/notifications")).GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync("/api/users")).StatusCode);
    }
}
