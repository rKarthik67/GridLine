using Microsoft.AspNetCore.Mvc;
using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Services;

namespace Preconic.Controllers;

[Tags("Price roll-up")]
public sealed class SummaryController : ApiControllerBase
{
    [HttpGet("versions/{id:long}/price-roll-up")]
    public async Task<IActionResult> GetPriceRollUp(long id)
    {
        await using var w = await Work.Begin(HttpContext);       // read only: never committed
        await Access.Version(w, id, "viewer");
        return Reply(await SummaryService.Build(w, id));
    }

    [HttpGet("versions/{id:long}/fee-carve-outs")]
    public async Task<IActionResult> GetFeeCarveOuts(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        await Access.Version(w, id, "viewer");
        return Reply(await SummaryService.CarveOuts(w, id));
    }

    [HttpPut("versions/{id:long}/fee-carve-outs")]
    public async Task<IActionResult> SetFeeCarveOuts(long id, [FromBody] CarveOutsIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        if (body.FeeExcludes?.Any(x => !SummaryService.FeeParts.Contains(x)) == true)
        {
            throw ApiException.Bad("Fee carve-outs can only be: genreq, precon, genconds, reserves, bond, cover.");
        }
        if (body.ReservePrecon?.Any(x => !SummaryService.Reserves.Contains(x)) == true
            || body.ReserveGenconds?.Any(x => !SummaryService.Reserves.Contains(x)) == true)
        {
            throw ApiException.Bad("Unknown reserve.");
        }
        if (body.FeePct is < 0 or > 100)
        {
            throw ApiException.Bad("Fee must be between 0 and 100%.");
        }
        await w.Exec(
            """
            UPDATE ProjectVersion
            SET ApplyFeeExcludes = coalesce(@a, ApplyFeeExcludes), FeeExcludes = coalesce(@fe, FeeExcludes),
              ExcludeGenreqFromDirect = coalesce(@eg, ExcludeGenreqFromDirect),
                ReservePrecon = coalesce(@rp, ReservePrecon), ReserveGenconds = coalesce(@rg, ReserveGenconds),
                ChangedBy = @u
            WHERE VersionId = @id
            """,
            new
            {
                id,
                a = body.ApplyFeeExcludes,
                fe = body.FeeExcludes?.Distinct().ToArray(),
                eg = body.ExcludeGenreqFromDirect,
                rp = body.ReservePrecon?.Distinct().ToArray(),
                rg = body.ReserveGenconds?.Distinct().ToArray(),
                u = w.User.UserId,
            });
        if (body.FeePct is decimal fee)
        {
            await w.Exec("""
                INSERT INTO VersionMarkup (VersionId, MarkupCode, RatePct) VALUES (@id, 'fee', @fee)
                ON CONFLICT (VersionId, MarkupCode) DO UPDATE SET RatePct = @fee, FixedAmount = NULL
                """, new { id, fee });
            await w.Exec("UPDATE ProjectVersion SET FeePct = @fee WHERE VersionId = @id", new { fee, id });
        }
        await Recalc.Summary(w, id, "feecarveouts.update");
        await w.Log(s.ProjectId, id, "feecarveouts.update", "version", id, after: body);
        await w.Commit();
        return Ok(await SummaryService.Build(w, id));
    }

    [HttpPost("versions/{id:long}/indirect")]
    public async Task<IActionResult> AddIndirect(long id, [FromBody] SummaryIndirectIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Version(w, id);
        if (string.IsNullOrWhiteSpace(body.ItemName))
        {
            throw ApiException.Bad("Give the line a name.");
        }
        var iid = await w.Scalar<long>(
            """
            INSERT INTO IndirectItem (VersionId, ItemName, Amount, OutsideFee, SortOrder, Description, IsOff)
            VALUES (@id, @n, coalesce(@a, 0), coalesce(@o, false),
              coalesce(@so, (SELECT coalesce(max(SortOrder), 0) + 1 FROM IndirectItem WHERE VersionId = @id)),
              nullif(trim(@d), ''), coalesce(@off, false))
            RETURNING IndirectId
            """,
            new
            {
                id,
                n = body.ItemName.Trim(),
                a = body.Amount,
                o = body.OutsideFee,
                so = body.SortOrder,
                d = body.Description,
                off = body.IsOff,
            });
        await Recalc.Summary(w, id, "indirect.create");
        await w.Log(s.ProjectId, id, "indirect.create", "indirect", iid, after: body);
        await w.Commit();
        return Ok(await SummaryService.Build(w, id));
    }

    [HttpPatch("indirect/{id:long}")]
    public async Task<IActionResult> UpdateIndirect(long id, [FromBody] SummaryIndirectIn body)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Indirect(w, id);
        if (body.ItemName is not null && string.IsNullOrWhiteSpace(body.ItemName))
        {
            throw ApiException.Bad("The line needs a name.");
        }
        await w.Exec(
            """
            UPDATE IndirectItem
            SET ItemName = coalesce(trim(@n), ItemName), Amount = coalesce(@a, Amount),
              OutsideFee = coalesce(@o, OutsideFee), SortOrder = coalesce(@so, SortOrder),
              Description = CASE WHEN @d IS NULL THEN Description ELSE nullif(trim(@d), '') END,
                IsOff = coalesce(@off, IsOff)
            WHERE IndirectId = @id
            """,
            new
            {
                id,
                n = body.ItemName,
                a = body.Amount,
                o = body.OutsideFee,
                so = body.SortOrder,
                d = body.Description,
                off = body.IsOff,
            });
        await Recalc.Summary(w, s.VersionId, "indirect.update");
        await w.Log(s.ProjectId, s.VersionId, "indirect.update", "indirect", id, after: body);
        await w.Commit();
        return Ok(await SummaryService.Build(w, s.VersionId));
    }

    [HttpDelete("indirect/{id:long}")]
    public async Task<IActionResult> DeleteIndirect(long id)
    {
        await using var w = await Work.Begin(HttpContext);
        var s = await Access.Indirect(w, id);
        await w.Exec("DELETE FROM IndirectItem WHERE IndirectId = @id", new { id });
        await Recalc.Summary(w, s.VersionId, "indirect.delete");
        await w.Log(s.ProjectId, s.VersionId, "indirect.delete", "indirect", id);
        await w.Commit();
        return Ok(await SummaryService.Build(w, s.VersionId));
    }
}
