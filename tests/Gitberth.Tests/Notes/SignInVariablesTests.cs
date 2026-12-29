using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Notes;

namespace Gitberth.Tests.Notes;

/// <summary>Which of an app's variables are for signing in to it: templates' and well-known apps', and the ones that only look like it.</summary>
public sealed class SignInVariablesTests
{
    private static string Of(string image, params string[] env) => string.Join(" | ", SignInVariables.Of(
        [.. env.Select(e => e.Split('=', 2)).Select(kv => new EnvSetting(kv[0], kv[1]))], image).Select(v => $"{v.Key}={v.Value}{(v.Secret ? "" : " (shown)")}"));

    [Theory]
    // The templates' own.
    [InlineData("ADMIN_USER=admin|ADMIN_PASSWORD=pw1|TZ=UTC", "ADMIN_USER=admin (shown) | ADMIN_PASSWORD=pw1")]
    [InlineData("ADMIN_PASSWORD=pw1|API_PASSWORD=pw2|ADMIN_USERNAME=admin", "ADMIN_USERNAME=admin (shown) | ADMIN_PASSWORD=pw1 | API_PASSWORD=pw2")]
    [InlineData("PASSWORD=pw1", "PASSWORD=pw1")]
    [InlineData("MASTER_KEY=key1", "MASTER_KEY=key1")]
    [InlineData("ADMIN_TOKEN=token1", "ADMIN_TOKEN=token1")]
    // Well-known images'.
    [InlineData("GF_SECURITY_ADMIN_USER=me|GF_SECURITY_ADMIN_PASSWORD=pw1|GF_SERVER_ROOT_URL=https://x", "GF_SECURITY_ADMIN_USER=me (shown) | GF_SECURITY_ADMIN_PASSWORD=pw1")]
    [InlineData("KEYCLOAK_ADMIN=me|KEYCLOAK_ADMIN_PASSWORD=pw1", "KEYCLOAK_ADMIN=me (shown) | KEYCLOAK_ADMIN_PASSWORD=pw1")]
    [InlineData("PGADMIN_DEFAULT_EMAIL=a@example.com|PGADMIN_DEFAULT_PASSWORD=pw1", "PGADMIN_DEFAULT_EMAIL=a@example.com (shown) | PGADMIN_DEFAULT_PASSWORD=pw1")]
    [InlineData("MINIO_ROOT_USER=me|MINIO_ROOT_PASSWORD=pw1", "MINIO_ROOT_USER=me (shown) | MINIO_ROOT_PASSWORD=pw1")]
    [InlineData("ME_CONFIG_BASICAUTH_USERNAME=me|ME_CONFIG_BASICAUTH_PASSWORD=pw1|ME_CONFIG_MONGODB_ADMIN_PASSWORD=pw2", "ME_CONFIG_BASICAUTH_USERNAME=me (shown) | ME_CONFIG_BASICAUTH_PASSWORD=pw1")]
    [InlineData("DOCKER_INFLUXDB_INIT_USERNAME=me|DOCKER_INFLUXDB_INIT_PASSWORD=pw1|DOCKER_INFLUXDB_INIT_ADMIN_TOKEN=t1",
        "DOCKER_INFLUXDB_INIT_USERNAME=me (shown) | DOCKER_INFLUXDB_INIT_PASSWORD=pw1 | DOCKER_INFLUXDB_INIT_ADMIN_TOKEN=t1")]
    [InlineData("ADMIN_USER_NAME=me|ADMIN_USER_EMAIL=a@example.com|ADMIN_USER_PWD=pw1", "ADMIN_USER_NAME=me (shown) | ADMIN_USER_EMAIL=a@example.com (shown) | ADMIN_USER_PWD=pw1")]
    [InlineData("WEBPASSWORD=pw1", "WEBPASSWORD=pw1")]
    [InlineData("FTLCONF_webserver_api_password=pw1", "FTLCONF_webserver_api_password=pw1")]
    [InlineData("ELASTIC_PASSWORD=pw1|JUPYTER_TOKEN=t1", "ELASTIC_PASSWORD=pw1 | JUPYTER_TOKEN=t1")]
    [InlineData("HASURA_GRAPHQL_ADMIN_SECRET=s1", "HASURA_GRAPHQL_ADMIN_SECRET=s1")]
    [InlineData("USERNAME=me|PASSWORD=pw1", "USERNAME=me (shown) | PASSWORD=pw1")]
    // Not for signing in to it.
    [InlineData("DB_PASSWORD=pw1|DB_ROOT_PASSWORD=pw2|DATABASE_URL=postgres://a:b@db/x", "")]
    [InlineData("POSTGRES_USER=app|POSTGRES_PASSWORD=pw1|MYSQL_ROOT_PASSWORD=pw2|RABBITMQ_DEFAULT_PASS=pw3", "")]
    [InlineData("SMTP_PASSWORD=pw1|MAIL_ADMIN_PASSWORD=pw2|AWS_ACCESS_KEY=k|S3_ACCESS_KEY=k", "")]
    [InlineData("OPENAI_API_KEY=k|STRIPE_SECRET_KEY=k|APP_KEY=k|APP_SECRET=s|JWT_SECRET=s|ADMIN_JWT_SECRET=s|ACCESS_TOKEN_SALT=s|GITHUB_TOKEN=t", "")]
    [InlineData("ADMIN_USER=me|ADMIN_EMAIL=a@example.com", "")]
    [InlineData("ADMIN_PASSWORD=", "")]
    [InlineData("ADMIN_PASSWORD=$2b$10$N9qo8uLOickgx2ZMRZoMye|ADMIN_TOKEN=$argon2id$v=19$m=65540", "")]
    [InlineData("ADMIN_PASSWORD_FILE=/run/secrets/pw|_=x", "")]
    public void The_variables_somebody_signs_in_with_are_found(string env, string expected) => Assert.Equal(expected, Of("ghcr.io/acme/app:1", env.Split('|')));

    [Fact]
    public void A_databases_own_user_and_password_are_its_sign_in()
    {
        Assert.Equal("POSTGRES_USER=app (shown) | POSTGRES_PASSWORD=pw1", Of("postgres:18", "POSTGRES_USER=app", "POSTGRES_PASSWORD=pw1", "POSTGRES_DB=app"));
        Assert.Equal("MYSQL_ROOT_PASSWORD=pw2", Of("mysql:9", "MYSQL_ROOT_PASSWORD=pw2"));
    }

    [Fact]
    public void What_only_previews_or_an_environment_get_isnt_the_apps_and_a_user_name_marked_secret_stays_hidden()
    {
        EnvSetting[] env =
        [
            new("ADMIN_PASSWORD", "for previews", Scope: EnvScope.Preview), new("ADMIN_PASSWORD", "for staging", Scope: EnvScope.Environment, Environment: "staging"),
            new("ADMIN_PASSWORD", "pw1", Scope: EnvScope.Production), new("ADMIN_USER", "me", Secret: true),
        ];
        Assert.Equal([("ADMIN_USER", "me", true), ("ADMIN_PASSWORD", "pw1", true)], SignInVariables.Of(env, "acme/app").Select(v => (v.Key, v.Value, v.Secret)));
        Assert.DoesNotContain("pw1", string.Join(' ', SignInVariables.Of(env, "acme/app")));
    }
}
