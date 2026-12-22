using System.Security.Claims;
using Azmcp.Server.Authentication;
using Azmcp.Server.Hosting;
using Azmcp.Server.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Azmcp.Server.Tests;

public sealed class AuthenticationTests()
{
    internal const string Tenant = "11111111-1111-1111-1111-111111111111";
    internal const string Client = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public void HttpFailsClosedWithoutIdentityConfiguration() =>
        Assert.Throws<ToolInputException>(() => EntraSettings.Load(Configuration(), Cloud()));

    [Theory]
    [InlineData(null, "https://login.chinacloudapi.cn/")]
    [InlineData("AzurePublic", "https://login.microsoftonline.com/")]
    [InlineData("AzureChina", "https://login.chinacloudapi.cn/")]
    public void CloudSelectsTheEntraAuthority(string? name, string authority)
    {
        var configuration = Configuration(new() { ["AzureAuth:Cloud"] = name });
        Assert.Equal(authority, AzureCloudSettings.Load(configuration).AuthorityHost.AbsoluteUri);
    }

    [Theory]
    [InlineData("AzureChina", "https://login.partner.microsoftonline.cn", "/oauth21/2026-08")]
    [InlineData("AzurePublic", "https://login.microsoftonline.com", "/v2.0")]
    public void TokenIssuerAndAuthorizationServerFollowCloudProfile(string cloud, string host, string profile)
    {
        var configuration = Configuration(new()
        {
            ["Entra:TenantId"] = Tenant,
            ["Entra:ClientId"] = Client,
            ["Mcp:Resource"] = "https://example.com/mcp",
            ["AzureAuth:Cloud"] = cloud
        });
        var entra = EntraSettings.Load(configuration, AzureCloudSettings.Load(configuration));

        Assert.Equal($"{host}/{Tenant}/v2.0", entra.Authority);
        Assert.Equal($"{host}/{Tenant}{profile}", entra.AuthorizationServer);
    }

    [Fact]
    public void DefaultCloudUsesChinaGraphEndpoints()
    {
        var cloud = AzureCloudSettings.Load(Configuration());

        Assert.Equal("https://microsoftgraph.chinacloudapi.cn/", cloud.GraphEndpoint.AbsoluteUri);
        Assert.Equal("https://microsoftgraph.chinacloudapi.cn/.default", cloud.GraphTokenScope);
    }

    [Fact]
    public void PublicCloudUsesGlobalGraphEndpoints()
    {
        var cloud = AzureCloudSettings.Load(
            Configuration(new() { ["AzureAuth:Cloud"] = "AzurePublic" }));

        Assert.Equal("https://graph.microsoft.com/", cloud.GraphEndpoint.AbsoluteUri);
        Assert.Equal("https://graph.microsoft.com/.default", cloud.GraphTokenScope);
    }

    [Theory]
    [InlineData("")]
    [InlineData("AzureChnia")]
    public void UnknownCloudFailsClosed(string name) =>
        Assert.Throws<ToolInputException>(() =>
            AzureCloudSettings.Load(Configuration(new() { ["AzureAuth:Cloud"] = name })));

    [Fact]
    public void OboRequiresClientCredentials()
    {
        var configuration = Configuration(new()
        {
            ["Entra:TenantId"] = Tenant,
            ["Entra:ClientId"] = Client,
            ["AzureAuth:Strategy"] = "OnBehalfOf",
            ["Mcp:Resource"] = "http://localhost:5000/mcp"
        });

        Assert.Throws<ToolInputException>(() => EntraSettings.Load(configuration, Cloud()));
    }

    [Fact]
    public void HttpDefaultsToHostingIdentity()
    {
        var configuration = Configuration(new()
        {
            ["Entra:TenantId"] = Tenant,
            ["Entra:ClientId"] = Client,
            ["Mcp:Resource"] = "http://localhost:5000/mcp"
        });

        Assert.False(EntraSettings.Load(configuration, Cloud()).UseOnBehalfOf);
    }

    [Theory]
    [InlineData("http://example.com/mcp")]
    [InlineData("https://example.com/mcp?token=example")]
    [InlineData("https://example.com/another-path")]
    public void MetadataRejectsUnsafeResourceIdentifiers(string resource)
    {
        var configuration = Configuration(new()
        {
            ["Entra:TenantId"] = Tenant,
            ["Entra:ClientId"] = Client,
            ["AzureAuth:Strategy"] = "HostingEnvironmentIdentity",
            ["Mcp:Resource"] = resource
        });

        Assert.Throws<ToolInputException>(() => EntraSettings.Load(configuration, Cloud()));
    }

    [Theory]
    [InlineData("scp", "Mcp.Tools.Basic", true)]
    [InlineData("scp", "unrelated Mcp.Tools.Basic", true)]
    [InlineData("scp", "Mcp.Tools.Basic.Fake", false)]
    [InlineData("scp", "Mcp.Tools.ReadWrite", false)]
    [InlineData("roles", "Mcp.Tools.Basic.All", true)]
    [InlineData("roles", "Mcp.Tools.ReadWrite.All", false)]
    [InlineData("roles", "Reader", false)]
    public void AuthorizationRequiresExactScopeOrRole(string type, string value, bool allowed) =>
        Assert.Equal(allowed, EntraSettings.HasToolPermission(Principal(new Claim(type, value))));

    [Theory]
    [InlineData("scp", "Mcp.Tools.Isolate", true)]
    [InlineData("scp", "unrelated Mcp.Tools.Isolate", true)]
    [InlineData("roles", "Mcp.Tools.Isolate.All", true)]
    [InlineData("roles", "Mcp.Tools.Basic.All", false)]
    public void IsolationAuthorizationRequiresDedicatedScopeOrRole(string type, string value, bool allowed) =>
        Assert.Equal(allowed, EntraSettings.HasIsolationPermission(Principal(new Claim(type, value))));

    [Fact]
    public void OboRejectsCrossTenantAndApplicationOnlyCallers()
    {
        Assert.Throws<UnauthorizedAccessException>(() =>
            OnBehalfOfTokenCredentialProvider.ValidateCaller(
                Principal(new("tid", Tenant), new("roles", EntraSettings.RequiredRole)), Tenant));
        Assert.Throws<UnauthorizedAccessException>(() =>
            OnBehalfOfTokenCredentialProvider.ValidateCaller(
                Principal(new("tid", Tenant), new("scp", EntraSettings.RequiredScope), new("idtyp", "app")), Tenant));
        Assert.Throws<UnauthorizedAccessException>(() =>
            OnBehalfOfTokenCredentialProvider.ValidateCaller(
                Principal(new("tid", Client), new("scp", EntraSettings.RequiredScope)), Tenant));

        OnBehalfOfTokenCredentialProvider.ValidateCaller(
            Principal(new("tid", Tenant), new("scp", EntraSettings.RequiredScope)), Tenant);
    }

    [Fact]
    public void ApplicationCallerIdentityUsesTenantAndServicePrincipalObjectId()
    {
        const string servicePrincipalObjectId = "55555555-5555-5555-5555-555555555555";
        var caller = CreateApplicationCaller(servicePrincipalObjectId);

        Assert.Equal($"{Tenant}:{servicePrincipalObjectId}", caller.GetRequiredCallerId());
    }

    [Fact]
    public void DifferentAgentServicePrincipalsHaveDifferentCallerIdentities()
    {
        var first = CreateApplicationCaller("55555555-5555-5555-5555-555555555555")
            .GetRequiredCallerId();
        var second = CreateApplicationCaller("66666666-6666-6666-6666-666666666666")
            .GetRequiredCallerId();

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void AgentInstancesUsingSameServicePrincipalShareCallerIdentity()
    {
        const string servicePrincipalObjectId = "55555555-5555-5555-5555-555555555555";

        var first = CreateApplicationCaller(servicePrincipalObjectId).GetRequiredCallerId();
        var second = CreateApplicationCaller(servicePrincipalObjectId).GetRequiredCallerId();

        Assert.Equal(first, second);
    }

    [Fact]
    public async Task OboReadsTheAuthenticatedTokenForEachInvocation()
    {
        var principal = Principal(new("tid", Tenant), new("scp", EntraSettings.RequiredScope));
        var context = new DefaultHttpContext { User = principal };
        var properties = new AuthenticationProperties();
        properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = "fake-user-assertion" }]);
        var authentication = Substitute.For<IAuthenticationService>();
        authentication.AuthenticateAsync(context, Arg.Any<string?>()).Returns(
            AuthenticateResult.Success(new AuthenticationTicket(principal, properties, "test")));
        using var services = new ServiceCollection().AddSingleton(authentication).BuildServiceProvider();
        context.RequestServices = services;
        var provider = new OnBehalfOfTokenCredentialProvider(
            new HttpContextAccessor { HttpContext = context },
            new(Tenant, Client, "fake-test-client-secret", new Uri("http://localhost/mcp"), true, Cloud()));

        var first = await provider.GetCredentialAsync(TestContext.Current.CancellationToken);
        var second = await provider.GetCredentialAsync(TestContext.Current.CancellationToken);

        Assert.NotSame(first, second);
        await authentication.Received(2).AuthenticateAsync(context, Arg.Any<string?>());
    }

    [Theory]
    [InlineData("--transport", "invalid")]
    [InlineData("--transport")]
    [InlineData("--urls")]
    [InlineData("--unknown", "value")]
    [InlineData("--urls", "http://0.0.0.0:5000")]
    [InlineData("--urls", "http://localhost:5000", "--urls", "http://localhost:5001")]
    public void StartupRejectsInvalidOrUnsafeOptions(params string[] args) =>
        Assert.Throws<ToolInputException>(() => ServerOptions.Parse(args));

    [Fact]
    public void StartupAcceptsHttpBindingAndReadOnly()
    {
        var options = ServerOptions.Parse(
            ["server", "start", "--urls", "https://localhost:5001", "--read-only"]);

        Assert.Equal("https://localhost:5001", options.Urls);
        Assert.True(options.ReadOnly);
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "test"));

    private static HttpIsolationCallerContext CreateApplicationCaller(string objectId)
    {
        var principal = Principal(
            new Claim("tid", Tenant),
            new Claim("oid", objectId),
            new Claim("idtyp", "app"),
            new Claim("roles", EntraSettings.RequiredIsolationRole));
        return new HttpIsolationCallerContext(
            new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext { User = principal }
            });
    }

    private static IConfiguration Configuration(Dictionary<string, string?>? values = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(values ?? []).Build();

    private static AzureCloudSettings Cloud() => AzureCloudSettings.Load(Configuration());
}
