namespace Bengine.Tests;

using System.Net;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// The HTTP contract every generated API keeps, whatever its language: run against
/// the shop's CRUD flows (<see cref="FlowSamples.Shop"/>) on an empty database.
/// </summary>
internal static class ApiContract
{
    public static async Task VerifyAsync(Uri url)
    {
        using var http = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(30) };
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("health")).StatusCode);

        // Create: defaults fill what the body lacks; validation and constraints answer 400 and 409.
        var ann = await SendAsync(http, HttpMethod.Post, "users", """{"email":"ann@x.io","age":31}""", 201);
        var annId = Integer(ann, "id");
        Assert.Equal("ann@x.io", (string?)ann!["email"]);
        Assert.Equal(31, Integer(ann, "age"));
        Assert.True((bool)ann["active"]!);
        Assert.False(string.IsNullOrEmpty((string?)ann["created_at"]));

        var invalid = await SendAsync(http, HttpMethod.Post, "users", """{"age":200}""", 400);
        Assert.NotNull(invalid!["errors"]!["email"]);
        Assert.NotNull(invalid["errors"]!["age"]);
        Assert.NotNull((await SendAsync(http, HttpMethod.Post, "users", """{"email":"no-at-sign"}""", 400))!["errors"]!["email"]);
        Assert.NotNull((await SendAsync(http, HttpMethod.Post, "users", """{"email":5}""", 400))!["errors"]!["email"]);
        Assert.NotNull((await SendAsync(http, HttpMethod.Post, "users", """{"email":null}""", 400))!["errors"]!["email"]);
        await SendAsync(http, HttpMethod.Post, "users", "not json", 400);
        await SendAsync(http, HttpMethod.Post, "users", """{"email":"ann@x.io"}""", 409);

        // Get.
        Assert.Equal("ann@x.io", (string?)(await SendAsync(http, HttpMethod.Get, $"users/{annId}", null, 200))!["email"]);
        await SendAsync(http, HttpMethod.Get, "users/999999", null, 404);
        await SendAsync(http, HttpMethod.Get, "users/abc", null, 400);

        // Update: the validated fields are required, the others keep their values; null clears.
        await SendAsync(http, HttpMethod.Put, $"users/{annId}", """{"age":40}""", 400);
        var updated = await SendAsync(http, HttpMethod.Put, $"users/{annId}", """{"email":"ann@y.io","age":40}""", 200);
        Assert.Equal("ann@y.io", (string?)updated!["email"]);
        Assert.Equal(40, Integer(updated, "age"));
        Assert.True((bool)updated["active"]!);
        updated = await SendAsync(http, HttpMethod.Put, $"users/{annId}", """{"email":"ann@y.io","age":null}""", 200);
        Assert.Null(updated!["age"]);
        await SendAsync(http, HttpMethod.Put, "users/999999", """{"email":"zed@y.io"}""", 404);

        // List: pages, sorting, filters.
        var bob = await SendAsync(http, HttpMethod.Post, "users", """{"email":"bob@x.io","age":25,"active":false}""", 201);
        var bobId = Integer(bob, "id");
        var page = await SendAsync(http, HttpMethod.Get, "users?sort=-id&pageSize=1", null, 200);
        Assert.Single(page!["items"]!.AsArray());
        Assert.Equal(bobId, Integer(page["items"]![0], "id"));
        Assert.True((bool)page["hasMore"]!);
        Assert.Equal(1, Integer(page, "page"));
        Assert.Equal(1, Integer(page, "pageSize"));
        var second = await SendAsync(http, HttpMethod.Get, "users?sort=id&page=2&pageSize=1", null, 200);
        Assert.Equal(bobId, Integer(second!["items"]![0], "id"));
        Assert.False((bool)second["hasMore"]!);
        var byEmail = await SendAsync(http, HttpMethod.Get, "users?email=ann%40y.io", null, 200);
        Assert.Equal(annId, Integer(byEmail!["items"]!.AsArray().Single(), "id"));
        var inactive = await SendAsync(http, HttpMethod.Get, "users?active=false", null, 200);
        Assert.Equal(bobId, Integer(inactive!["items"]!.AsArray().Single(), "id"));
        Assert.Equal(2, (await SendAsync(http, HttpMethod.Get, "users", null, 200))!["items"]!.AsArray().Count);
        await SendAsync(http, HttpMethod.Get, "users?sort=nope", null, 400);
        await SendAsync(http, HttpMethod.Get, "users?pageSize=0", null, 400);
        await SendAsync(http, HttpMethod.Get, "users?age=old", null, 400);

        // Orders: decimals, dates, and a foreign key.
        var order = await SendAsync(http, HttpMethod.Post, "orders", $$"""{"user_id":{{annId}},"total":12.5,"placed_on":"2024-05-01","note":"first"}""", 201);
        Assert.Equal(12.5m, order!["total"]!.GetValue<decimal>());
        Assert.Equal("2024-05-01", (string?)order["placed_on"]);
        Assert.Equal("first", (string?)order["note"]);
        await SendAsync(http, HttpMethod.Post, "orders", """{"user_id":999999,"total":1,"placed_on":"2024-05-01"}""", 409);
        await SendAsync(http, HttpMethod.Post, "orders", $$"""{"user_id":{{annId}},"total":1,"placed_on":"May 1"}""", 400);

        // Delete: a referenced row is refused; a deleted row is gone.
        await SendAsync(http, HttpMethod.Delete, $"users/{annId}", null, 409);
        Assert.Null(await SendAsync(http, HttpMethod.Delete, $"users/{bobId}", null, 204));
        await SendAsync(http, HttpMethod.Get, $"users/{bobId}", null, 404);
        await SendAsync(http, HttpMethod.Delete, $"users/{bobId}", null, 404);
    }

    private static long Integer(JsonNode? node, string name) => node![name]!.GetValue<long>();

    private static async Task<JsonNode?> SendAsync(HttpClient http, HttpMethod method, string path, string? body, int status)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"{method} /{path} {body} answered {(int)response.StatusCode}, not {status}: {text}");
        if (text.Length == 0)
        {
            return null;
        }

        var json = JsonNode.Parse(text);
        if (status >= 400)
        {
            Assert.False(string.IsNullOrEmpty((string?)json!["error"]), $"{method} /{path} answered {text} without an error message.");
        }

        return json;
    }
}
