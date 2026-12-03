using Touchline.Api.Tests.Auth;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Touchline.Api.Social.Services;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Api;

public sealed class IntegrityKeysTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static string Key32() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static IntegrityOptions Configured(string? pem = null) => new()
    {
        SigningKeys = [new SigningKeyOption { Id = "k1", PrivateKeyPem = pem ?? ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem() }],
        EncryptionKeys = [new EncryptionKeyOption { Id = "e1", Key = Key32() }],
        LookupKey = Key32(),
    };

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void Throwaway_keys_are_allowed_only_in_development_and_testing(string env)
    {
        using var keys = IntegrityKeys.Create(new IntegrityOptions(), new Env(env));
        Assert.True(keys.IsEphemeral);
        Assert.Equal(64, keys.Signing.Sign([1, 2, 3]).Bytes.Length);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Production_never_uses_a_throwaway_key(string env)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => IntegrityKeys.Create(new IntegrityOptions(), new Env(env)));
        Assert.Contains("only in Development and Testing", ex.Message);
        // Signing keys alone aren't enough either: encryption keys are required too.
        var partial = Configured();
        partial.EncryptionKeys.Clear();
        Assert.Throws<InvalidOperationException>(() => IntegrityKeys.Create(partial, new Env(env)));
    }

    [Fact]
    public void Configured_keys_are_used_and_a_single_line_pem_works()
    {
        var pem = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem().Replace("\r", "").Replace("\n", "\\n");
        using var keys = IntegrityKeys.Create(Configured(pem), new Env("Production"));
        Assert.False(keys.IsEphemeral);
        Assert.Equal("k1", keys.Signing.ActiveKeyId);
        Assert.Equal("e1", keys.Encryption.ActiveKeyId);
        Assert.Empty(IntegrityKeys.Problems(Configured(pem)));
    }

    [Fact]
    public void Problems_name_the_setting_and_never_echo_the_value()
    {
        var options = Configured("-----BEGIN PRIVATE KEY-----\nTOPSECRETVALUE\n-----END PRIVATE KEY-----");
        options.LookupKey = "TOPSECRETLOOKUP";
        var problems = string.Join(" ", IntegrityKeys.Problems(options));
        Assert.Contains("Social:Integrity:SigningKeys", problems);
        Assert.Contains("Social:Integrity:EncryptionKeys / LookupKey", problems);
        Assert.DoesNotContain("TOPSECRET", problems);
    }

    [Fact]
    public async Task Public_keys_endpoint_lists_the_active_key()
    {
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, new TestTokens());
        var response = await api.CreateClient().GetAsync("/api/v1/social/integrity/keys");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var key = body.GetProperty("keys")[0];
        Assert.Equal("ES256", key.GetProperty("alg").GetString());
        Assert.Equal("P-256", key.GetProperty("crv").GetString());
        Assert.True(key.GetProperty("active").GetBoolean());
        Assert.False(body.ToString().Contains("PRIVATE", StringComparison.OrdinalIgnoreCase));

        using var imported = ECDsa.Create();
        imported.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key.GetProperty("spki").GetString()!), out _);
        Assert.Equal(256, imported.KeySize);
    }

    [Fact]
    public void A_chain_race_is_recognised_and_other_errors_are_not()
    {
        Assert.True(LedgerWriter.IsChainRace(new PostgresException("social.ledger: prev_hash does not match the head of chain thread:1", "ERROR", "ERROR", "23505")));
        Assert.False(LedgerWriter.IsChainRace(new PostgresException("duplicate key value violates unique constraint \"uq_calls_author_fixture_template\"", "ERROR", "ERROR", "23505")));
        Assert.False(LedgerWriter.IsChainRace(new PostgresException("prev_hash does not match", "ERROR", "ERROR", "23514")));
    }
}
