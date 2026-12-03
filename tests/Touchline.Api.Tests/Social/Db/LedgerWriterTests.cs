using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Touchline.Api.Social.Services;
using Touchline.Social.Core.Integrity;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>LedgerWriter against a real database as social_api_user: chains, signatures, races.</summary>
[Collection(DbCollection.Name)]
public sealed class LedgerWriterTests(PostgresFixture db)
{
    private LedgerWriter Writer => db.Api.Services.GetRequiredService<LedgerWriter>();
    private LedgerReader Reader => db.Api.Services.GetRequiredService<LedgerReader>();
    private IntegrityKeys Keys => db.Api.Services.GetRequiredService<IntegrityKeys>();

    private static string NewChain() => $"thread:{PostgresFixture.Next()}";

    private Task<LedgerAppend> AppendPost(string chain, long recordId, string body = "hello") =>
        Writer.InSignedTransactionAsync(async tx =>
        {
            var at = Timestamps.Now(TimeProvider.System);
            return await Writer.AppendAsync(tx, chain, RecordTypes.Post, recordId, Records.Post(recordId, 1, null, 1, "take", body, at), at);
        });

    [SkippableFact]
    public async Task Appends_form_a_signed_unbroken_chain()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var chain = NewChain();
        var first = await AppendPost(chain, PostgresFixture.Next());
        var second = await AppendPost(chain, PostgresFixture.Next());
        var third = await AppendPost(chain, PostgresFixture.Next());

        Assert.Equal(Hashing.ZeroHash, first.PrevHash);
        Assert.Equal(first.EntryHash, second.PrevHash);
        Assert.Equal(second.EntryHash, third.PrevHash);
        Assert.Equal(Keys.Signing.ActiveKeyId, third.KeyId);

        var entries = await Reader.ChainAsync(chain);
        Assert.Equal([first.Seq, second.Seq, third.Seq], entries.Select(e => e.Seq));
        var check = ChainVerifier.Verify(chain, entries, Keys.Signing);
        Assert.True(check.Ok, check.Problem);
    }

    [SkippableFact]
    public async Task Twenty_concurrent_appends_to_one_chain_give_one_unbroken_chain()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var chain = NewChain();
        var appends = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => AppendPost(chain, PostgresFixture.Next(), $"post {i}"))));

        var entries = await Reader.ChainAsync(chain);
        Assert.Equal(20, entries.Count);
        Assert.Equal(appends.Select(a => a.Seq).Order(), entries.Select(e => e.Seq));
        var check = ChainVerifier.Verify(chain, entries, Keys.Signing);
        Assert.True(check.Ok, check.Problem);
        Assert.Equal(20, check.EntriesChecked);
        Assert.Equal(20, entries.Select(e => Hashing.ToHex(e.PrevHash)).Distinct().Count());
    }

    [SkippableFact]
    public async Task Concurrent_appends_to_different_chains_dont_interfere()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var chains = Enumerable.Range(0, 4).Select(_ => NewChain()).ToList();
        await Task.WhenAll(chains.SelectMany(c => Enumerable.Range(0, 5).Select(_ => Task.Run(() => AppendPost(c, PostgresFixture.Next())))));
        foreach (var chain in chains)
        {
            var check = ChainVerifier.Verify(chain, await Reader.ChainAsync(chain), Keys.Signing);
            Assert.True(check.Ok, check.Problem);
            Assert.Equal(5, check.EntriesChecked);
        }
    }

    [SkippableFact]
    public async Task A_rolled_back_transaction_leaves_no_entry()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var chain = NewChain();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Writer.InSignedTransactionAsync<int>(async tx =>
        {
            var at = Timestamps.Now(TimeProvider.System);
            await Writer.AppendAsync(tx, chain, RecordTypes.Post, PostgresFixture.Next(), Records.Post(1, 1, null, 1, "take", "x", at), at);
            throw new InvalidOperationException("content row failed");
        }));
        Assert.Empty(await Reader.ChainAsync(chain));
    }

    [SkippableFact]
    public async Task A_race_retries_the_whole_transaction_once()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var chain = NewChain();
        var attempts = 0;
        var result = await Writer.InSignedTransactionAsync(async tx =>
        {
            attempts++;
            var at = Timestamps.Now(TimeProvider.System);
            var id = PostgresFixture.Next();
            var append = await Writer.AppendAsync(tx, chain, RecordTypes.Post, id, Records.Post(id, 1, null, 1, "take", "x", at), at);
            if (attempts == 1) throw new PostgresException("social.ledger: prev_hash does not match the head of chain " + chain, "ERROR", "ERROR", "23505");
            return append;
        });
        Assert.Equal(2, attempts);
        Assert.Single(await Reader.ChainAsync(chain));
        Assert.Equal(Hashing.ZeroHash, result.PrevHash);

        var tries = 0;
        await Assert.ThrowsAsync<PostgresException>(() => Writer.InSignedTransactionAsync<int>(_ =>
        {
            tries++;
            throw new PostgresException("social.ledger: prev_hash does not match the head of chain " + chain, "ERROR", "ERROR", "23505");
        }));
        Assert.Equal(2, tries);
    }

    [SkippableFact]
    public async Task The_database_refuses_an_entry_that_doesnt_extend_the_head()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var chain = NewChain();
        await AppendPost(chain, PostgresFixture.Next());
        await using var conn = new NpgsqlConnection(db.Db.ApiConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
            VALUES ($1, 'post', $2, $3, $3, $4, $5, 'k', clock_timestamp())
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = chain });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (long)PostgresFixture.Next() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = Hashing.ZeroHash });
        cmd.Parameters.Add(new NpgsqlParameter { Value = new byte[32].Select((_, i) => (byte)i).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter { Value = new byte[64] });
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.True(LedgerWriter.IsChainRace(ex));
    }

    [SkippableFact]
    public async Task Stored_times_read_back_identical_so_hashes_recompute()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var chain = NewChain();
        var append = await AppendPost(chain, PostgresFixture.Next());
        var entry = (await Reader.ChainAsync(chain)).Single();
        Assert.Equal(append.EntryHash, entry.ToEntry().ComputeEntryHash());
        Assert.Equal(TimeSpan.Zero, entry.CreatedAt.Offset);
    }

    [SkippableFact]
    public async Task Untruncated_time_or_mismatched_record_type_is_refused()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var at = Timestamps.Now(TimeProvider.System);
        await Assert.ThrowsAsync<ArgumentException>(() => Writer.InSignedTransactionAsync(tx =>
            Writer.AppendAsync(tx, NewChain(), RecordTypes.Post, 1, Records.Post(1, 1, null, 1, "take", "x", at), at.AddTicks(1))));
        await Assert.ThrowsAsync<ArgumentException>(() => Writer.InSignedTransactionAsync(tx =>
            Writer.AppendAsync(tx, NewChain(), RecordTypes.Call, 1, Records.Post(1, 1, null, 1, "take", "x", at), at)));
    }
}
