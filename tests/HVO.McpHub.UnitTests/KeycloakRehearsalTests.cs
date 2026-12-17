using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HVO.McpHub.Abstractions;
using Xunit;
using Xunit.Sdk;

namespace HVO.McpHub.UnitTests;

public class KeycloakRehearsalTests
{
    private const string Website = "hvo-website";
    private const string AudienceScope = "hvo-mcp-audience";
    private const string Audience = "https://mcp.hualapaivalleyobservatory.org/mcp";
    private const string RegistrationPolicy = "org.keycloak.services.clientregistration.policy.ClientRegistrationPolicy";

    [Fact]
    public void RealmContainsOnlySanitizedConfiguration()
    {
        using var realm = ReadInfraFile("hvo-realm.json");
        var root = realm.RootElement;

        Assert.Equal("hvo", root.GetProperty("realm").GetString());
        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal("external", root.GetProperty("sslRequired").GetString());
        Assert.False(root.GetProperty("registrationAllowed").GetBoolean());
        Assert.Equal("RS256", root.GetProperty("defaultSignatureAlgorithm").GetString());

        var properties = PropertyNames(root).ToArray();
        Assert.Single(properties, name => name == "realm");
        Assert.DoesNotContain(properties, name => name.Equals("users", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(properties, IsCredentialField);
    }

    [Fact]
    public void InteractiveClientsRequireS256AndHaveExactCallbacks()
    {
        using var realm = ReadInfraFile("hvo-realm.json");
        var root = realm.RootElement;
        var clients = root.GetProperty("clients").EnumerateArray().ToArray();

        Assert.Equal(
            new[] { "hvo-pkce-rehearsal", Website },
            clients.Where(client => client.GetProperty("standardFlowEnabled").GetBoolean())
                .Select(client => client.GetProperty("clientId").GetString()).Order(StringComparer.Ordinal));

        foreach (var client in clients)
        {
            Assert.True(client.GetProperty("enabled").GetBoolean());
            Assert.Equal("openid-connect", client.GetProperty("protocol").GetString());
            Assert.False(client.GetProperty("implicitFlowEnabled").GetBoolean());
            Assert.False(client.GetProperty("directAccessGrantsEnabled").GetBoolean());
            Assert.False(client.GetProperty("fullScopeAllowed").GetBoolean());
            Assert.Empty(Strings(client, "webOrigins"));
        }

        var website = Find(root.GetProperty("clients"), "clientId", Website);
        var pkce = Find(root.GetProperty("clients"), "clientId", "hvo-pkce-rehearsal");
        foreach (var client in new[] { website, pkce })
        {
            Assert.False(client.GetProperty("serviceAccountsEnabled").GetBoolean());
            Assert.Equal("S256", client.GetProperty("attributes").GetProperty("pkce.code.challenge.method").GetString());
        }

        Assert.False(website.GetProperty("publicClient").GetBoolean());
        Assert.Equal("client-secret", website.GetProperty("clientAuthenticatorType").GetString());
        Assert.Equal("http://127.0.0.1:18080/signin-oidc", Assert.Single(Strings(website, "redirectUris")));
        Assert.Equal("http://127.0.0.1:18080/signout-callback-oidc",
            website.GetProperty("attributes").GetProperty("post.logout.redirect.uris").GetString());
        Assert.True(pkce.GetProperty("publicClient").GetBoolean());
        Assert.Equal("http://127.0.0.1:18081/callback", Assert.Single(Strings(pkce, "redirectUris")));

        var roles = root.GetProperty("roles").GetProperty("client").GetProperty(Website);
        Assert.Equal(new[] { "Admin", "User" },
            roles.EnumerateArray().Select(role => role.GetProperty("name").GetString()).Order(StringComparer.Ordinal));

        var mapper = Find(website.GetProperty("protocolMappers"), "protocolMapper", "oidc-usermodel-client-role-mapper");
        var config = mapper.GetProperty("config");
        Assert.Equal(Website, config.GetProperty("usermodel.clientRoleMapping.clientId").GetString());
        Assert.Equal("roles", config.GetProperty("claim.name").GetString());
        Assert.Equal("String", config.GetProperty("jsonType.label").GetString());
        Assert.Equal("true", config.GetProperty("multivalued").GetString());
        Assert.Equal("true", config.GetProperty("id.token.claim").GetString());
        Assert.Equal("true", config.GetProperty("access.token.claim").GetString());
    }

    [Fact]
    public void ServiceClientsHaveDistinctAudiencesAndOnlyReadScopes()
    {
        using var realm = ReadInfraFile("hvo-realm.json");
        var root = realm.RootElement;
        var scopes = root.GetProperty("clientScopes");
        Assert.Equal(
            HvoScopes.AllScopes.Order(StringComparer.Ordinal),
            scopes.EnumerateArray().Select(scope => scope.GetProperty("name").GetString()!)
                .Where(name => name.StartsWith("hvo:", StringComparison.Ordinal)).Order(StringComparer.Ordinal));

        var audience = Find(scopes, "name", AudienceScope);
        var mapper = Find(audience.GetProperty("protocolMappers"), "protocolMapper", "oidc-audience-mapper");
        Assert.Equal(Audience, mapper.GetProperty("config").GetProperty("included.custom.audience").GetString());
        Assert.Equal("true", mapper.GetProperty("config").GetProperty("access.token.claim").GetString());

        var clients = root.GetProperty("clients");
        Assert.Equal(new[] {
            "hvo-mcp-service-rehearsal", "hvo-other-service", "hvo-pkce-rehearsal",
            Website, "hvo-wrong-audience-service"
        }, clients.EnumerateArray().Select(client => client.GetProperty("clientId").GetString()).Order(StringComparer.Ordinal));
        var service = Find(clients, "clientId", "hvo-mcp-service-rehearsal");
        var other = Find(clients, "clientId", "hvo-other-service");
        var wrongAudience = Find(clients, "clientId", "hvo-wrong-audience-service");
        foreach (var client in new[] { service, other, wrongAudience })
        {
            Assert.False(client.GetProperty("publicClient").GetBoolean());
            Assert.False(client.GetProperty("standardFlowEnabled").GetBoolean());
            Assert.True(client.GetProperty("serviceAccountsEnabled").GetBoolean());
            Assert.Equal("client-secret", client.GetProperty("clientAuthenticatorType").GetString());
            Assert.Empty(Strings(client, "redirectUris"));
        }

        Assert.Equal(new[] { "basic", AudienceScope }, Strings(service, "defaultClientScopes"));
        var readOnlyScopes = new[] {
            HvoScopes.CamerasRead, HvoScopes.PowerRead, HvoScopes.RoofRead, HvoScopes.SkyRead, HvoScopes.WeatherRead
        };
        var serviceOptionalScopes = Strings(service, "optionalClientScopes").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(readOnlyScopes, serviceOptionalScopes);
        Assert.DoesNotContain(HvoScopes.NotifySend, serviceOptionalScopes);
        Assert.DoesNotContain(HvoScopes.NotifyUrgent, serviceOptionalScopes);
        Assert.DoesNotContain(HvoScopes.RoofControl, serviceOptionalScopes);
        foreach (var negativeClient in new[] { other, wrongAudience })
        {
            Assert.Equal("basic", Assert.Single(Strings(negativeClient, "defaultClientScopes")));
            Assert.Empty(Strings(negativeClient, "optionalClientScopes"));
        }
        Assert.False(other.TryGetProperty("protocolMappers", out _));
        var wrongMapper = Assert.Single(wrongAudience.GetProperty("protocolMappers").EnumerateArray());
        Assert.Equal("oidc-audience-mapper", wrongMapper.GetProperty("protocolMapper").GetString());
        var wrongConfig = wrongMapper.GetProperty("config");
        Assert.Equal("https://other.example.invalid/api", wrongConfig.GetProperty("included.custom.audience").GetString());
        Assert.Equal("true", wrongConfig.GetProperty("access.token.claim").GetString());
        Assert.False(wrongConfig.TryGetProperty("included.client.audience", out _));

        Assert.All(clients.EnumerateArray(), client =>
        {
            var assigned = Strings(client, "defaultClientScopes").Concat(Strings(client, "optionalClientScopes"));
            Assert.Empty(assigned.Intersect(HvoScopes.PrivilegedScopes, StringComparer.Ordinal));
        });
    }

    [Fact]
    public void AnonymousRegistrationHasNoTrustedHostsAndDcrHasNoPrivilegedScopes()
    {
        using var realm = ReadInfraFile("hvo-realm.json");
        var root = realm.RootElement;
        var defaults = Strings(root, "defaultDefaultClientScopes").Concat(Strings(root, "defaultOptionalClientScopes"));
        Assert.Empty(defaults.Intersect(HvoScopes.PrivilegedScopes, StringComparer.Ordinal));

        var policies = root.GetProperty("components").GetProperty(RegistrationPolicy).EnumerateArray().ToArray();
        var anonymous = policies.Where(policy => policy.GetProperty("subType").GetString() == "anonymous").ToArray();
        var trustedHosts = Assert.Single(anonymous, policy => policy.GetProperty("providerId").GetString() == "trusted-hosts").GetProperty("config");
        Assert.Empty(Strings(trustedHosts, "trusted-hosts"));
        Assert.Equal("true", Assert.Single(Strings(trustedHosts, "host-sending-registration-request-must-match")));
        Assert.Equal("true", Assert.Single(Strings(trustedHosts, "client-uris-must-match")));

        foreach (var context in new[] { "anonymous", "authenticated" })
        {
            var scopePolicy = Assert.Single(policies, policy =>
                policy.GetProperty("subType").GetString() == context &&
                policy.GetProperty("providerId").GetString() == "allowed-client-templates");
            var config = scopePolicy.GetProperty("config");
            Assert.Equal("false", Assert.Single(Strings(config, "allow-default-scopes")));
            Assert.Empty(Strings(config, "allowed-client-scopes"));
        }
    }

    [Fact]
    public void ComposePinsOfficialImagesAndKeepsIngressOnLoopback()
    {
        using var compose = ReadInfraFile("rehearsal", "compose.yaml");
        var root = compose.RootElement;
        var services = root.GetProperty("services");
        var database = services.GetProperty("postgres");
        var keycloak = services.GetProperty("keycloak");

        Assert.Equal(new[] { "keycloak", "postgres" }, services.EnumerateObject().Select(service => service.Name).Order(StringComparer.Ordinal));
        Assert.Matches(@"\Apostgres:16\.[0-9]+-alpine\z", database.GetProperty("image").GetString());
        Assert.Matches(@"\Aquay\.io/keycloak/keycloak:26\.[0-9]+\.[0-9]+\z", keycloak.GetProperty("image").GetString());
        Assert.False(database.TryGetProperty("ports", out _));
        Assert.False(database.TryGetProperty("network_mode", out _));
        Assert.Equal("database", Assert.Single(Strings(database, "networks")));
        Assert.True(root.GetProperty("networks").GetProperty("database").GetProperty("internal").GetBoolean());
        Assert.False(keycloak.TryGetProperty("network_mode", out _));
        Assert.Equal(new[] { "127.0.0.1:${KC_HTTP_PORT:-18085}:8080", "127.0.0.1:${KC_MANAGEMENT_PORT:-19000}:9000" },
            Strings(keycloak, "ports"));

        var environment = keycloak.GetProperty("environment");
        Assert.Equal("true", environment.GetProperty("KC_HEALTH_ENABLED").GetString());
        Assert.Equal("true", environment.GetProperty("KC_HTTP_MANAGEMENT_HEALTH_ENABLED").GetString());
        Assert.Equal("xforwarded", environment.GetProperty("KC_PROXY_HEADERS").GetString());
        Assert.Equal("http://127.0.0.1:${KC_HTTP_PORT:-18085}", environment.GetProperty("KC_HOSTNAME").GetString());
    }

    [Fact]
    public void ComposeCredentialsMustBeSuppliedAtRuntime()
    {
        using var compose = ReadInfraFile("rehearsal", "compose.yaml");
        ValidateComposeAuthentication(compose.RootElement);
    }

    [Fact]
    public void ComposeValidatorRejectsAKeycloakPasswordCommandFlag()
    {
        using var compose = ReadInfraFile("rehearsal", "compose.yaml");
        var mutated = JsonNode.Parse(compose.RootElement.GetRawText())!;
        mutated["services"]!["keycloak"]!["command"]!.AsArray().Add("--db-password=synthetic-fixture");
        using var fixture = JsonDocument.Parse(mutated.ToJsonString());

        var error = Assert.Throws<TrueException>(() => ValidateComposeAuthentication(fixture.RootElement));
        Assert.Contains("Unexpected Keycloak command", error.Message);
    }

    [Fact]
    public void ComposeValidatorRejectsPostgresTrustAuthentication()
    {
        using var compose = ReadInfraFile("rehearsal", "compose.yaml");
        var mutated = JsonNode.Parse(compose.RootElement.GetRawText())!;
        mutated["services"]!["postgres"]!["environment"]!["POSTGRES_HOST_AUTH_METHOD"] = "trust";
        using var fixture = JsonDocument.Parse(mutated.ToJsonString());

        var error = Assert.Throws<TrueException>(() => ValidateComposeAuthentication(fixture.RootElement));
        Assert.Contains("Unexpected postgres environment keys", error.Message);
    }

    private static void ValidateComposeAuthentication(JsonElement compose)
    {
        var services = compose.GetProperty("services");
        var database = services.GetProperty("postgres");
        var keycloak = services.GetProperty("keycloak");
        Assert.True(Strings(keycloak, "command").SequenceEqual(["start-dev", "--import-realm"], StringComparer.Ordinal),
            "Unexpected Keycloak command.");
        Assert.False(database.TryGetProperty("command", out _));
        Assert.True(Strings(database.GetProperty("healthcheck"), "test").SequenceEqual(
            ["CMD-SHELL", "pg_isready -h 127.0.0.1 -U \"$$POSTGRES_USER\" -d \"$$POSTGRES_DB\""], StringComparer.Ordinal),
            "Unexpected PostgreSQL healthcheck command.");

        var databaseEnvironment = new Dictionary<string, string>
        {
            ["POSTGRES_DB"] = "keycloak",
            ["POSTGRES_USER"] = "${REHEARSAL_DB_USER:?Generate a rehearsal database user}",
            ["POSTGRES_PASSWORD"] = "${REHEARSAL_DB_PASSWORD:?Generate a rehearsal database password}",
        };
        var keycloakEnvironment = new Dictionary<string, string>
        {
            ["KC_DB"] = "postgres",
            ["KC_DB_URL"] = "jdbc:postgresql://postgres:5432/keycloak",
            ["KC_DB_USERNAME"] = databaseEnvironment["POSTGRES_USER"],
            ["KC_DB_PASSWORD"] = databaseEnvironment["POSTGRES_PASSWORD"],
            ["KC_BOOTSTRAP_ADMIN_USERNAME"] = "${REHEARSAL_ADMIN_USER:?Generate a rehearsal administrator}",
            ["KC_BOOTSTRAP_ADMIN_PASSWORD"] = "${REHEARSAL_ADMIN_PASSWORD:?Generate a rehearsal administrator password}",
            ["KC_HOSTNAME"] = "http://127.0.0.1:${KC_HTTP_PORT:-18085}",
            ["KC_HEALTH_ENABLED"] = "true",
            ["KC_METRICS_ENABLED"] = "true",
            ["KC_HTTP_MANAGEMENT_HEALTH_ENABLED"] = "true",
            ["KC_PROXY_HEADERS"] = "xforwarded",
        };
        ValidateEnvironment(database.GetProperty("environment"), databaseEnvironment, "postgres");
        ValidateEnvironment(keycloak.GetProperty("environment"), keycloakEnvironment, "keycloak");
        Assert.Equal(
            databaseEnvironment.Keys.Concat(keycloakEnvironment.Keys).Where(IsCredentialField).Order(StringComparer.Ordinal),
            PropertyNames(compose).Where(IsCredentialField).Order(StringComparer.Ordinal));
        Assert.All(services.EnumerateObject(), service =>
        {
            Assert.False(service.Value.TryGetProperty("env_file", out _));
            Assert.False(service.Value.TryGetProperty("entrypoint", out _));
        });
    }

    private static void ValidateEnvironment(JsonElement environment, Dictionary<string, string> expected, string service)
    {
        var keys = environment.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal);
        Assert.True(keys.SequenceEqual(expected.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal),
            $"Unexpected {service} environment keys.");
        foreach (var (name, value) in expected)
        {
            Assert.True(environment.GetProperty(name).GetString() == value, $"Unexpected {service} value for {name}.");
        }
    }

    private static JsonDocument ReadInfraFile(params string[] path)
    {
        // Compose accepts the JSON subset of YAML, so these checks need no extra parser dependency.
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "HVO.McpHub.sln")))
            {
                var file = Path.Combine([directory.FullName, "infra", "keycloak", .. path]);
                return JsonDocument.Parse(File.ReadAllText(file));
            }
        }

        throw new DirectoryNotFoundException("Could not locate the HVO.McpHub repository from the test output directory.");
    }

    private static bool IsCredentialField(string name) =>
        Regex.IsMatch(name, "password|secret|credential|username|postgres_user|private[_.-]?key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> PropertyNames(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                yield return property.Name;
                foreach (var name in PropertyNames(property.Value))
                    yield return name;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                foreach (var name in PropertyNames(item))
                    yield return name;
            }
        }
    }

    private static JsonElement Find(JsonElement array, string key, string value) =>
        Assert.Single(array.EnumerateArray(), element => element.GetProperty(key).GetString() == value);

    private static IEnumerable<string> Strings(JsonElement parent, string key) =>
        parent.GetProperty(key).EnumerateArray().Select(item => item.GetString()!);
}
