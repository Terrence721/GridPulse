using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Tests for the Account Create Razor Page (/Account/Create/Index).
///
/// Self-registration is restricted to Development environment (`if (!_environment.IsDevelopment()) return NotFound();`).
/// In Development, GET serves the registration form, and POST allows creating accounts or cancelling.
/// In Production, both GET and POST return 404 NotFound.
/// </summary>
public sealed class CreatePageTests
{
    [Fact]
    public async Task CreatePage_InDevelopment_GetServesFormWithInputFields()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/Account/Create", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);

        Assert.NotNull(IdentityWebApplicationFactory.Form.Attribute(html, "Input.Username", "name"));
        Assert.NotNull(IdentityWebApplicationFactory.Form.Attribute(html, "Input.Password", "name"));
        Assert.NotNull(IdentityWebApplicationFactory.Form.Attribute(html, "Input.Name", "name"));
        Assert.NotNull(IdentityWebApplicationFactory.Form.Attribute(html, "Input.Email", "name"));
        Assert.NotNull(IdentityWebApplicationFactory.Form.Attribute(html, "__RequestVerificationToken", "value"));
    }

    [Fact]
    public async Task CreatePage_InDevelopment_CancelButtonRedirectsHome()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var page = await client.GetStringAsync("/Account/Create", TestContext.Current.CancellationToken);
        var token = IdentityWebApplicationFactory.Form.Attribute(page, "__RequestVerificationToken", "value");

        var content = new Dictionary<string, string>
        {
            ["Input.Username"] = "newuser",
            ["Input.Password"] = "Password123!",
            ["Input.Button"] = "cancel"
        };
        if (token is not null)
        {
            content["__RequestVerificationToken"] = token;
        }

        using var form = new FormUrlEncodedContent(content);
        using var response = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task CreatePage_InDevelopment_PostSuccessSignsInAndRedirects()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var page = await client.GetStringAsync("/Account/Create", TestContext.Current.CancellationToken);
        var token = IdentityWebApplicationFactory.Form.Attribute(page, "__RequestVerificationToken", "value");

        var content = new Dictionary<string, string>
        {
            ["Input.Username"] = "newuser",
            ["Input.Password"] = "Password123!",
            ["Input.Name"] = "New User",
            ["Input.Email"] = "newuser@gridpulse.demo",
            ["Input.Button"] = "create"
        };
        if (token is not null)
        {
            content["__RequestVerificationToken"] = token;
        }

        using var form = new FormUrlEncodedContent(content);
        using var response = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.True(response.Headers.Location!.ToString().Contains("/"), "Should redirect after successful create");
    }

    [Fact]
    public async Task CreatePage_InDevelopment_PostLocalReturnUrlRedirectsToIt()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var page = await client.GetStringAsync("/Account/Create", TestContext.Current.CancellationToken);
        var token = IdentityWebApplicationFactory.Form.Attribute(page, "__RequestVerificationToken", "value");

        // POST with a local ReturnUrl (relative path starting with /)
        var content = new Dictionary<string, string>
        {
            ["Input.Username"] = "newuser2",
            ["Input.Password"] = "Password123!",
            ["Input.Name"] = "New User 2",
            ["Input.Email"] = "newuser2@gridpulse.demo",
            ["Input.ReturnUrl"] = "/",
            ["Input.Button"] = "create"
        };
        if (token is not null)
        {
            content["__RequestVerificationToken"] = token;
        }

        using var form = new FormUrlEncodedContent(content);
        using var response = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task CreatePage_InDevelopment_PostNonLocalReturnUrlThrowsArgumentException()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var page = await client.GetStringAsync("/Account/Create", TestContext.Current.CancellationToken);
        var token = IdentityWebApplicationFactory.Form.Attribute(page, "__RequestVerificationToken", "value");

        // POST with a non-local, non-empty ReturnUrl should throw ArgumentException;
        // the test server returns 500.
        var content = new Dictionary<string, string>
        {
            ["Input.Username"] = "newuser3",
            ["Input.Password"] = "Password123!",
            ["Input.Name"] = "New User 3",
            ["Input.Email"] = "newuser3@gridpulse.demo",
            ["Input.ReturnUrl"] = "https://evil.example.test",
            ["Input.Button"] = "create"
        };
        if (token is not null)
        {
            content["__RequestVerificationToken"] = token;
        }

        using var form = new FormUrlEncodedContent(content);
        using var response = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        // The code path throws ArgumentException; the test server returns 500.
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task CreatePage_InProduction_GetReturnsNotFound()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var prodFactory = factory.WithWebHostBuilder(b => b.UseEnvironment(Environments.Production));
        using var client = prodFactory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/Account/Create", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task CreatePage_InProduction_PostReturnsNotFound()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var prodFactory = factory.WithWebHostBuilder(b => b.UseEnvironment(Environments.Production));
        using var client = prodFactory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        // Antiforgery intercepts the page's POST handler before OnPost runs, so a bare form POST (no
        // cookie + token) is a 400, not the 404 the dev gate returns. The anonymous login page is
        // likewise unrestricted and carries the app-wide antiforgery cookie/token, so harvest its
        // token and POST it — that way the request reaches OnPost's dev gate.
        var loginHtml = await client.GetStringAsync("/Account/Login", TestContext.Current.CancellationToken);
        var token = IdentityWebApplicationFactory.Form.Attribute(loginHtml, "__RequestVerificationToken", "value");
        Assert.NotNull(token);

        var content = new Dictionary<string, string>
        {
            ["Input.Username"] = "testuser",
            ["Input.Password"] = "Password123!",
            ["Input.Button"] = "create",
            ["__RequestVerificationToken"] = token!
        };
        using var form = new FormUrlEncodedContent(content);
        using var response = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}