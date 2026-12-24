using App.Modules.Bookings.Data;
using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.User;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Users.Data;

// Read-only partner reporting. All source scans aggregate DB-side, with the
// pure domain calculator owning the final inclusive filter, month merge and
// chronological ordering.
public class PartnerEconomicsRepository(
  MainDbContext db,
  ILogger<PartnerEconomicsRepository> logger
) : IPartnerEconomicsRepository
{
  private sealed class PartnerDto
  {
    public string Id { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;
  }

  private sealed class PnlDayDto
  {
    public DateOnly Date { get; set; }

    public int Bookings { get; set; }

    public decimal Collected { get; set; }

    public decimal KtmbCost { get; set; }

    public decimal Deposits { get; set; }

    public decimal WithdrawalGross { get; set; }

    public decimal WithdrawalFeeIncome { get; set; }

    public int BoostCount { get; set; }

    public decimal BoostAmount { get; set; }

    public int GiftedBoostCount { get; set; }

    public int DistinctPassengers { get; set; }
  }

  public async Task<Result<PartnerUser[]>> ListPartners()
  {
    try
    {
      logger.LogInformation("Listing partner users");
      var partners = await db
        .Database.SqlQuery<PartnerDto>(
          $"""
          SELECT
            u."Id" AS "Id",
            u."Username" AS "Username",
            COALESCE(u."Email", '') AS "Email"
          FROM "Users" u
          WHERE EXISTS (
            SELECT 1
            FROM unnest(u."ExtraRoles") AS r(role)
            WHERE lower(r.role) = 'partner'
          )
          -- PDPA-wiped users clear ExtraRoles anyway; this keeps an
          -- anonymized row out of the listing even if roles are re-granted
          AND u."WipedAt" IS NULL
          ORDER BY u."Username", u."Id"
          """
        )
        .ToArrayAsync();

      return partners
        .Select(p => new PartnerUser
        {
          Id = p.Id,
          Username = p.Username,
          Email = p.Email,
        })
        .ToArray();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list partner users");
      return e;
    }
  }

  public async Task<Result<PartnerPnlRow[]>> Pnl(string userId, PartnerPnlQuery query)
  {
    try
    {
      logger.LogInformation("Computing partner P&L for User '{UserId}' with {@Query}", userId, query.ToJson());
      var sgt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
      var afterUtc = query.After.ToUtcRangeStart(sgt);
      var beforeUtc = query.Before.ToUtcRangeEndExclusive(sgt);
      var completedBooking = (byte)BookStatus.Completed;
      var completedWithdrawal = (byte)WithdrawStatus.Completed;
      var rates = await db.KtmbRates();

      // Resolve the user's wallet once, then scope every money source to it.
      // Bookings carry UserId rather than WalletId, so their arm follows the
      // same wallet -> user link before applying the standard request-
      // transaction revenue attribution and per-booking FX LATERAL.
      var days = await db
        .Database.SqlQuery<PnlDayDto>(
          $"""
          WITH wallet AS (
            SELECT w."Id", w."UserId"
            FROM "Wallets" w
            WHERE w."UserId" = {userId}
          )
          SELECT
            CAST(
              MIN(b."CompletedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date
            ) AS "Date",
            CAST(COUNT(*) AS int) AS "Bookings",
            SUM(t."Amount") AS "Collected",
            SUM(
              CASE
                WHEN b."KtmbAmount" IS NOT NULL AND b."KtmbCurrency" = 'SGD'
                  THEN b."KtmbAmount"
                WHEN b."KtmbAmount" IS NOT NULL AND b."KtmbCurrency" = 'MYR'
                  AND fx."Rate" IS NOT NULL
                  THEN b."KtmbAmount" * fx."Rate"
                ELSE 0
              END
            ) AS "KtmbCost",
            CAST(0 AS numeric) AS "Deposits",
            CAST(0 AS numeric) AS "WithdrawalGross",
            CAST(0 AS numeric) AS "WithdrawalFeeIncome",
            -- A FREE boost snapshots PriorityFee = NULL: Priority alone is
            -- consumption, while the amount actually paid is zero.
            CAST(COUNT(*) FILTER (WHERE b."Priority") AS int) AS "BoostCount",
            SUM(
              CASE
                WHEN b."Priority" THEN COALESCE(b."PriorityFee", 0)
                ELSE 0
              END
            ) AS "BoostAmount",
            -- Given by an admin for nothing: the partner collected no money for
            -- it. An admin boosting their OWN booking is not a gift to a partner.
            CAST(
              COUNT(*) FILTER (
                WHERE b."Priority"
                  AND COALESCE(b."PriorityFee", 0) = 0
                  AND b."PrioritizedBy" IS NOT NULL
                  AND b."PrioritizedBy" <> b."UserId"
              ) AS int
            ) AS "GiftedBoostCount",
            -- One account carrying many passenger passports is a reseller
            -- signal; NULL and empty legacy values do not count.
            CAST(
              COUNT(DISTINCT NULLIF(b."Passenger_PassportNumber", '')) AS int
            ) AS "DistinctPassengers"
          FROM "Bookings" b
          JOIN wallet w ON w."UserId" = b."UserId"
          JOIN "Transactions" t ON t."Id" = b."TransactionId"
          LEFT JOIN LATERAL (
            SELECT COALESCE(
              (
                SELECT m."Rate"
                FROM unnest({rates.Since}, {rates.Rates}) AS m("Since", "Rate")
                WHERE m."Since" <= b."CompletedAt"
                ORDER BY m."Since" DESC
                LIMIT 1
              ),
              (
                SELECT f."Rate"
                FROM "KtmbFxRates" f
                WHERE f."EffectiveAt" <= b."CompletedAt"
                ORDER BY f."EffectiveAt" DESC, f."CreatedAt" DESC, f."Id" DESC
                LIMIT 1
              )
            )
          ) AS fx("Rate") ON TRUE
          WHERE b."Status" = {completedBooking}
            AND b."CompletedAt" IS NOT NULL
            AND b."CompletedAt" >= {afterUtc}
            AND b."CompletedAt" < {beforeUtc}
          GROUP BY date_trunc(
            'month',
            b."CompletedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours'
          )

          UNION ALL

          SELECT
            CAST((p."CreatedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date) AS "Date",
            CAST(0 AS int) AS "Bookings",
            CAST(0 AS numeric) AS "Collected",
            CAST(0 AS numeric) AS "KtmbCost",
            SUM(p."CapturedAmount") AS "Deposits",
            CAST(0 AS numeric) AS "WithdrawalGross",
            CAST(0 AS numeric) AS "WithdrawalFeeIncome",
            CAST(0 AS int) AS "BoostCount",
            CAST(0 AS numeric) AS "BoostAmount",
            CAST(0 AS int) AS "GiftedBoostCount",
            CAST(0 AS int) AS "DistinctPassengers"
          FROM "Payments" p
          JOIN wallet w ON w."Id" = p."WalletId"
          WHERE p."Status" = 'SUCCEEDED'
            AND p."CreatedAt" >= {afterUtc}
            AND p."CreatedAt" < {beforeUtc}
          GROUP BY 1

          UNION ALL

          SELECT
            CAST((x."CompletedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date) AS "Date",
            CAST(0 AS int) AS "Bookings",
            CAST(0 AS numeric) AS "Collected",
            CAST(0 AS numeric) AS "KtmbCost",
            CAST(0 AS numeric) AS "Deposits",
            SUM(x."Amount") AS "WithdrawalGross",
            SUM(COALESCE(x."Fee", 0)) AS "WithdrawalFeeIncome",
            CAST(0 AS int) AS "BoostCount",
            CAST(0 AS numeric) AS "BoostAmount",
            CAST(0 AS int) AS "GiftedBoostCount",
            CAST(0 AS int) AS "DistinctPassengers"
          FROM "Withdrawals" x
          JOIN wallet w ON w."Id" = x."WalletId"
          WHERE x."Status" = {completedWithdrawal}
            AND x."CompletedAt" IS NOT NULL
            AND x."CompletedAt" >= {afterUtc}
            AND x."CompletedAt" < {beforeUtc}
          GROUP BY 1
          """
        )
        .ToArrayAsync();

      return PartnerPnlCalculator.Analyze(
        days.Select(d => new PartnerPnlDailySum
        {
          Date = d.Date,
          Bookings = d.Bookings,
          Collected = d.Collected,
          KtmbCost = d.KtmbCost,
          Deposits = d.Deposits,
          WithdrawalGross = d.WithdrawalGross,
          WithdrawalFeeIncome = d.WithdrawalFeeIncome,
          BoostCount = d.BoostCount,
          BoostAmount = d.BoostAmount,
          GiftedBoostCount = d.GiftedBoostCount,
          DistinctPassengers = d.DistinctPassengers,
        }),
        query.After,
        query.Before
      );
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to compute partner P&L for User '{UserId}' with {@Query}",
        userId,
        query.ToJson()
      );
      return e;
    }
  }
}
