namespace Touchline.Api.Social.Data;

/// <summary>SQL fragments shared by the read paths for the integrity verifier's results (review 2026-11-28, M5).</summary>
public static class IntegritySql
{
    /// <summary>
    /// The "verified" column: false when the background verifier recorded a failure for this record, true when its chain
    /// has been verified past the record's ledger entry, NULL when it hasn't been checked yet (or migration 003 isn't live).
    /// </summary>
    public static string Verified(bool hardening, string recordType, string idExpr, string seqExpr, string chainExpr) => hardening
        ? $"""
            CASE WHEN EXISTS (SELECT 1 FROM social.integrity_failures f WHERE f.record_type = '{recordType}' AND f.record_id = {idExpr}) THEN false
                 WHEN {seqExpr} <= (SELECT cv.verified_seq FROM social.chain_verification cv WHERE cv.chain = {chainExpr}) THEN true
            END
            """
        : "NULL::boolean";

    /// <summary>True when the verifier recorded a failure for this record (always false before 003).</summary>
    public static string Failed(bool hardening, string recordType, string idExpr) => hardening
        ? $"EXISTS (SELECT 1 FROM social.integrity_failures f WHERE f.record_type = '{recordType}' AND f.record_id = {idExpr})"
        : "false";
}
