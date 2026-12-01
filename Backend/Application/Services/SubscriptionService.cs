using System.Security.Cryptography;
using System.Text;
using Application.Common;
using Application.Common.Data;
using Application.DTos.Response;
using Application.Interfaces;
using Domain.Enums;
using Domain.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Application.Services;

public class SubscriptionService : ISubscriptionService
{
    private const int DefaultTrialDays = 7;

    private readonly IApplicationDbContext _db;
    private readonly IPaymentService _paymentService;
    private readonly ICompanyService _companyService;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IApplicationDbContext db,
        IPaymentService paymentService,
        ICompanyService companyService,
        ILogger<SubscriptionService> logger)
    {
        _db = db;
        _paymentService = paymentService;
        _companyService = companyService;
        _logger = logger;
    }

    public async Task<List<SubscriptionPlanResponse>> GetPlansAsync(UserType? userType = null, CancellationToken ct = default)
    {
        var query = _db.SubscriptionPlans
            .AsNoTracking()
            .Where(p => p.IsActive && !p.IsArchived);

        if (userType.HasValue)
            query = query.Where(p => p.UserType == userType.Value);

        var plans = await query
            .Select(p => new SubscriptionPlanResponse(
                p.Id,
                p.Name,
                p.Description,
                p.UserType,
                p.MonthlyPrice,
                p.YearlyPrice,
                p.MaxUsers,
                p.MaxDashboards,
                p.MaxAiQueriesPerMonth,
                p.IsActive,
                p.TrialDays
            ))
            .ToListAsync(ct);

        return plans;
    }

    public async Task<SubscriptionPlanResponse> GetPlanByIdAsync(Guid planId, CancellationToken ct = default)
    {
        var plan = await _db.SubscriptionPlans
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == planId && p.IsActive && !p.IsArchived, ct)
            ?? throw new KeyNotFoundException("Subscription plan not found.");

        return new SubscriptionPlanResponse(
            plan.Id,
            plan.Name,
            plan.Description,
            plan.UserType,
            plan.MonthlyPrice,
            plan.YearlyPrice,
            plan.MaxUsers,
            plan.MaxDashboards,
            plan.MaxAiQueriesPerMonth,
            plan.IsActive,
            plan.TrialDays
        );
    }

    public async Task<CheckoutResponse> CreateUserCheckoutSessionAsync(
        Guid userId, Guid planId, BillingPeriod period,
        string successUrl, string cancelUrl, CancellationToken ct = default)
    {
        var user = await _db.Users.FindAsync([userId], ct)
            ?? throw new KeyNotFoundException("User not found.");

        if (user.CompanyId is not null)
            throw new InvalidOperationException("You must leave your company before switching to an individual plan.");

        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        // Only a subscription whose paid period (plus the short renewal grace) has not ended
        // blocks a new checkout. A stale Active/Trial row must not lock the customer out.
        var hasActive = await _db.UserSubscriptions
            .Where(s => s.UserId == userId)
            .AnyAsync(SubscriptionQueries.IsActiveUser(cutoff), ct);

        if (hasActive)
            throw new InvalidOperationException("You already have an active subscription.");

        var plan = await _db.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == planId && p.IsActive, ct)
            ?? throw new KeyNotFoundException("Subscription plan not found.");

        var price = period == BillingPeriod.Monthly ? plan.MonthlyPrice : plan.YearlyPrice;

        var existingSubscription = await _db.UserSubscriptions
            .AsNoTracking()
            .OrderByDescending(s => s.StartDate)
            .FirstOrDefaultAsync(s => s.UserId == userId, ct);

        var userEmail = user.Email ?? throw new InvalidOperationException("User email is required for payment processing.");
        var trialDays = await ResolveTrialDaysAsync(userId, userEmail, plan.TrialDays ?? DefaultTrialDays, existingSubscription?.TrialEndDate, ct);
        var customerId = user.StripeCustomerId is not null
            ? await _paymentService.EnsureCustomerExistsAsync(user.StripeCustomerId, userEmail, user.Id, ct)
            : await _paymentService.GetOrCreateCustomerAsync(userEmail, user.Id, ct);

        if (customerId != user.StripeCustomerId)
        {
            user.StripeCustomerId = customerId;
            await _db.SaveChangesAsync(ct);
        }

        var priceId = period == BillingPeriod.Monthly ? plan.StripeMonthlyPriceId : plan.StripeYearlyPriceId;

        return await _paymentService.CreateCheckoutSessionAsync(
            customerId, user.Id, planId, plan.Name, price, priceId, period,
            trialDays, successUrl, cancelUrl, ct);
    }

    public async Task<CheckoutResponse> CreateCompanyCheckoutSessionAsync(
        Guid companyId, Guid planId, BillingPeriod period, Guid actorId,
        string successUrl, string cancelUrl, CancellationToken ct = default)
    {
        var company = await _db.Companies
            .FirstOrDefaultAsync(c => c.Id == companyId, ct)
            ?? throw new KeyNotFoundException("Company not found.");

        if (company.OwnerId != actorId)
            throw new UnauthorizedAccessException("Only the company owner can manage subscriptions.");

        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        var companyHasActive = await _db.CompanySubscriptions
            .Where(s => s.CompanyId == companyId)
            .AnyAsync(SubscriptionQueries.IsActiveCompany(cutoff), ct);

        if (companyHasActive)
            throw new InvalidOperationException("This company already has an active subscription.");

        var owner = await _db.Users.FindAsync([actorId], ct)
            ?? throw new KeyNotFoundException("Owner not found.");

        var plan = await _db.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == planId && p.IsActive, ct)
            ?? throw new KeyNotFoundException("Subscription plan not found.");

        var price = period == BillingPeriod.Monthly ? plan.MonthlyPrice : plan.YearlyPrice;

        var existingSubscription = await _db.CompanySubscriptions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.CompanyId == companyId, ct);

        var existingUserSubscription = await _db.UserSubscriptions
            .AsNoTracking()
            .OrderByDescending(s => s.StartDate)
            .FirstOrDefaultAsync(s => s.UserId == actorId, ct);

        var ownerEmail = owner.Email ?? throw new InvalidOperationException("Owner email is required for payment processing.");
        var trialDays = await ResolveTrialDaysAsync(
            actorId,
            ownerEmail,
            plan.TrialDays ?? DefaultTrialDays,
            existingSubscription?.TrialEndDate ?? existingUserSubscription?.TrialEndDate,
            ct);
        var customerId = owner.StripeCustomerId is not null
            ? await _paymentService.EnsureCustomerExistsAsync(owner.StripeCustomerId, ownerEmail, owner.Id, ct)
            : await _paymentService.GetOrCreateCustomerAsync(ownerEmail, owner.Id, ct);

        if (customerId != owner.StripeCustomerId)
        {
            owner.StripeCustomerId = customerId;
            await _db.SaveChangesAsync(ct);
        }

        var priceId = period == BillingPeriod.Monthly ? plan.StripeMonthlyPriceId : plan.StripeYearlyPriceId;

        return await _paymentService.CreateCompanyCheckoutSessionAsync(
            customerId, owner.Id, companyId, planId, plan.Name, price, priceId, period,
            trialDays, successUrl, cancelUrl, ct);
    }

    public async Task<CheckoutResponse> UpgradeToCompanyAsync(
        Guid userId, string companyName, Guid planId, BillingPeriod period,
        string successUrl, string cancelUrl, CancellationToken ct = default)
    {
        var user = await _db.Users.FindAsync([userId], ct)
            ?? throw new KeyNotFoundException("User not found.");

        if (user.UserType != UserType.Individual)
            throw new InvalidOperationException("Only individual users can upgrade to a company.");

        if (user.CompanyId is not null)
        {
            var cutoff = DateTime.UtcNow - SubscriptionTiming.RenewalGrace;

            var companyHasActive = await _db.CompanySubscriptions
                .Where(s => s.CompanyId == user.CompanyId)
                .AnyAsync(SubscriptionQueries.IsActiveCompany(cutoff), ct);

            if (companyHasActive)
                throw new InvalidOperationException("Your company already has an active subscription.");

            return await CreateCompanyCheckoutSessionAsync(
                user.CompanyId.Value, planId, period, userId, successUrl, cancelUrl, ct);
        }

        var plan = await _db.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == planId && p.IsActive, ct)
            ?? throw new KeyNotFoundException("Subscription plan not found.");

        if (plan.UserType != UserType.Company)
            throw new InvalidOperationException("This plan is not a company plan.");

        var companyResponse = await _companyService.CreateAsync(userId, companyName, ct);

        // The individual plan is cancelled once the company checkout is confirmed (see
        // HandleCheckoutCompletedAsync). Cancelling it here would strip access if the customer
        // abandons the Stripe checkout.
        var existingSubscription = await _db.UserSubscriptions
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .Where(SubscriptionQueries.IsActiveUser(DateTime.UtcNow))
            .FirstOrDefaultAsync(ct);

        var historicalSubscription = await _db.UserSubscriptions
            .AsNoTracking()
            .OrderByDescending(s => s.StartDate)
            .FirstOrDefaultAsync(s => s.UserId == userId, ct);

        var price = period == BillingPeriod.Monthly ? plan.MonthlyPrice : plan.YearlyPrice;

        var upgradeEmail = user.Email ?? throw new InvalidOperationException("User email is required for payment processing.");
        var trialDays = await ResolveTrialDaysAsync(
            userId,
            upgradeEmail,
            plan.TrialDays ?? DefaultTrialDays,
            existingSubscription?.TrialEndDate ?? historicalSubscription?.TrialEndDate,
            ct);
        var customerId = user.StripeCustomerId is not null
            ? await _paymentService.EnsureCustomerExistsAsync(user.StripeCustomerId, upgradeEmail, user.Id, ct)
            : await _paymentService.GetOrCreateCustomerAsync(upgradeEmail, user.Id, ct);

        if (customerId != user.StripeCustomerId)
        {
            user.StripeCustomerId = customerId;
            await _db.SaveChangesAsync(ct);
        }

        var priceId = period == BillingPeriod.Monthly ? plan.StripeMonthlyPriceId : plan.StripeYearlyPriceId;

        return await _paymentService.CreateCompanyCheckoutSessionAsync(
            customerId, user.Id, companyResponse.Id, planId, plan.Name, price, priceId, period,
            trialDays, successUrl, cancelUrl, ct);
    }

    public async Task ConfirmCheckoutSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var evt = await _paymentService.RetrieveCheckoutSessionAsync(sessionId, ct)
            ?? throw new InvalidOperationException("Checkout session not found or payment not completed.");

        await HandleCheckoutCompletedAsync(evt, ct);
    }

    public async Task HandleStripeWebhookAsync(string body, string signature, CancellationToken ct = default)
    {
        var paymentEvent = await _paymentService.HandleWebhookAsync(body, signature);

        if (paymentEvent.StripeEventId is not null)
        {
            var alreadyProcessed = await _db.ProcessedStripeEvents
                .AnyAsync(e => e.Id == paymentEvent.StripeEventId, ct);

            if (alreadyProcessed)
            {
                _logger.LogInformation(
                    "Skipping already processed Stripe event {EventId} ({Type}).",
                    paymentEvent.StripeEventId, paymentEvent.Type);
                return;
            }
        }

        try
        {
            switch (paymentEvent.Type)
            {
                case "checkout.session.completed":
                    await HandleCheckoutCompletedAsync(paymentEvent, ct);
                    break;

                case "customer.subscription.created":
                    // The subscription is created by the same checkout; make sure the row exists
                    // and then apply Stripe's authoritative period/status to it.
                    await HandleCheckoutCompletedAsync(paymentEvent, ct);
                    await HandleSubscriptionUpdatedAsync(paymentEvent, ct);
                    break;

                case "customer.subscription.updated":
                case "customer.subscription.paused":
                case "customer.subscription.resumed":
                    await HandleSubscriptionUpdatedAsync(paymentEvent, ct);
                    break;

                case "invoice.paid":
                    await HandleInvoicePaidAsync(paymentEvent, ct);
                    break;

                case "invoice.payment_failed":
                    HandleInvoicePaymentFailed(paymentEvent);
                    break;

                case "customer.subscription.deleted":
                    await HandleSubscriptionDeletedAsync(paymentEvent, ct);
                    break;
            }

            if (paymentEvent.StripeEventId is not null)
            {
                _db.ProcessedStripeEvents.Add(new ProcessedStripeEvent
                {
                    Id = paymentEvent.StripeEventId,
                    Type = paymentEvent.Type,
                    ProcessedAt = DateTime.UtcNow
                });

                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (ex.IsUniqueViolation())
                {
                    // Another delivery of the same event inserted the marker first. The handler
                    // is idempotent, so acknowledging this delivery is safe.
                    _logger.LogInformation(
                        "Stripe event {EventId} ({Type}) was already recorded by a concurrent delivery.",
                        paymentEvent.StripeEventId, paymentEvent.Type);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing Stripe webhook {Type}.", paymentEvent.Type);
            throw;
        }
    }

    public async Task<int?> GetMaxDashboardsAsync(Guid userId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        var userSub = await _db.UserSubscriptions
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .Where(SubscriptionQueries.IsActiveUser(cutoff))
            .Select(s => new { s.Plan.MaxDashboards })
            .FirstOrDefaultAsync(ct);

        if (userSub is not null)
            return userSub.MaxDashboards;

        var companyId = await _db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.CompanyId)
            .FirstOrDefaultAsync(ct);

        if (!companyId.HasValue)
            return null;

        var companySub = await _db.CompanySubscriptions
            .AsNoTracking()
            .Where(s => s.CompanyId == companyId.Value)
            .Where(SubscriptionQueries.IsActiveCompany(cutoff))
            .Select(s => new { s.Plan.MaxDashboards })
            .FirstOrDefaultAsync(ct);

        return companySub?.MaxDashboards;
    }

    public async Task<bool> HasActiveSubscriptionAsync(Guid userId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        // Fallback: an Active row whose paid period has ended counts as inactive if the
        // customer.subscription.deleted webhook was missed (cancel-at-period-end relies on it).
        // A short grace window keeps a late renewal webhook from locking the customer out.
        var userSubActive = await _db.UserSubscriptions
            .Where(s => s.UserId == userId)
            .AnyAsync(SubscriptionQueries.IsActiveUser(cutoff), ct);

        if (userSubActive)
            return true;

        var companyId = await _db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.CompanyId)
            .FirstOrDefaultAsync(ct);

        return companyId.HasValue && await _db.CompanySubscriptions
            .Where(s => s.CompanyId == companyId.Value)
            .AnyAsync(SubscriptionQueries.IsActiveCompany(cutoff), ct);
    }

    public async Task<bool> CompanyHasActiveSubscriptionAsync(Guid companyId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        return await _db.CompanySubscriptions
            .Where(s => s.CompanyId == companyId)
            .AnyAsync(SubscriptionQueries.IsActiveCompany(cutoff), ct);
    }

    public async Task<int> ReconcileSubscriptionsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var graceCutoff = now - SubscriptionTiming.RenewalGrace;
        var recoveryCutoff = now - SubscriptionTiming.ExpiryRecoveryWindow;
        var changed = 0;

        var endedUserSubscriptions = await _db.UserSubscriptions
            .Where(s => ((s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Trial) &&
                         ((s.EndDate != null && s.EndDate <= graceCutoff) ||
                          (s.EndDate == null && s.StripeSubscriptionId != null)))
                        // Recently expired rows are re-verified too, so a race that expired a live
                        // subscription can repair itself.
                        || (s.Status == SubscriptionStatus.Expired &&
                            s.StripeSubscriptionId != null &&
                            s.EndDate != null && s.EndDate >= recoveryCutoff))
            .ToListAsync(ct);

        foreach (var subscription in endedUserSubscriptions)
        {
            if (await ReconcileUserSubscriptionAsync(subscription, now, ct))
                changed++;
        }

        var endedCompanySubscriptions = await _db.CompanySubscriptions
            .Where(s => ((s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Trial) &&
                         ((s.EndDate != null && s.EndDate <= graceCutoff) ||
                          (s.EndDate == null && s.StripeSubscriptionId != null)))
                        || (s.Status == SubscriptionStatus.Expired &&
                            s.StripeSubscriptionId != null &&
                            s.EndDate != null && s.EndDate >= recoveryCutoff))
            .ToListAsync(ct);

        foreach (var subscription in endedCompanySubscriptions)
        {
            if (await ReconcileCompanySubscriptionAsync(subscription, now, ct))
                changed++;
        }

        var prunedEvents = await _db.ProcessedStripeEvents
            .Where(e => e.ProcessedAt < now - SubscriptionTiming.ProcessedEventRetention)
            .ExecuteDeleteAsync(ct);

        if (changed > 0 || prunedEvents > 0)
            await _db.SaveChangesAsync(ct);

        return changed;
    }

    /// <summary>
    /// A local row whose period ended while still marked Active/Trial is almost always a missed
    /// webhook. Verify against Stripe before revoking access: a paying customer must not lose
    /// access because one event was lost.
    /// </summary>
    private async Task<bool> ReconcileUserSubscriptionAsync(UserSubscription subscription, DateTime now, CancellationToken ct)
    {
        if (subscription.StripeSubscriptionId is not null)
        {
            SubscriptionSnapshot? snapshot;
            try
            {
                snapshot = await _paymentService.GetSubscriptionSnapshotAsync(subscription.StripeSubscriptionId, ct);
            }
            catch (Exception ex)
            {
                // Transient Stripe failure: leave the row untouched and retry on the next sweep.
                _logger.LogWarning(ex, "Could not reconcile user subscription {SubscriptionId}.", subscription.Id);
                return false;
            }

            if (snapshot is null)
            {
                // Missing in Stripe: the subscription no longer exists.
                subscription.Status = SubscriptionStatus.Canceled;
                subscription.EndDate = now;
                subscription.CancelAtPeriodEnd = false;
                return true;
            }

            if (snapshot.Status is "active" or "trialing")
            {
                // Stripe says the subscription is live, so never revoke access because of a
                // missed webhook. Repair the local date from Stripe. When even Stripe has no
                // future period end, use a short local window so the next sweep verifies again
                // instead of granting a whole month or year blind.
                var wasTrial = subscription.Status == SubscriptionStatus.Trial;
                subscription.Status = snapshot.Status == "trialing"
                    ? SubscriptionStatus.Trial
                    : SubscriptionStatus.Active;
                subscription.TrialEndDate = snapshot.TrialEnd;
                subscription.CancelAtPeriodEnd = snapshot.CancelAtPeriodEnd;

                var periodEnd = snapshot.CurrentPeriodEnd is { } currentEnd && currentEnd > now
                    ? currentEnd
                    : now + SubscriptionTiming.RenewalGrace;

                if (subscription.EndDate is null || periodEnd > subscription.EndDate)
                    subscription.EndDate = periodEnd;

                if (wasTrial && subscription.Status == SubscriptionStatus.Active)
                    await MarkTrialFingerprintsConsumedForSubscriptionAsync(subscription, ct);

                return true;
            }

            if (snapshot.Status is "canceled" or "incomplete_expired" or "unpaid")
            {
                subscription.Status = snapshot.Status == "canceled"
                    ? SubscriptionStatus.Canceled
                    : SubscriptionStatus.Expired;
                subscription.EndDate = now;
                subscription.CancelAtPeriodEnd = false;
                return true;
            }

            // "past_due", "incomplete" or an unknown status: Stripe is still retrying, so keep
            // the row for the next sweep instead of revoking access permanently.
            return false;
        }

        subscription.Status = SubscriptionStatus.Expired;
        subscription.CancelAtPeriodEnd = false;
        return true;
    }

    private async Task<bool> ReconcileCompanySubscriptionAsync(CompanySubscription subscription, DateTime now, CancellationToken ct)
    {
        if (subscription.StripeSubscriptionId is not null)
        {
            SubscriptionSnapshot? snapshot;
            try
            {
                snapshot = await _paymentService.GetSubscriptionSnapshotAsync(subscription.StripeSubscriptionId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not reconcile company subscription {SubscriptionId}.", subscription.Id);
                return false;
            }

            if (snapshot is null)
            {
                // Missing in Stripe: the subscription no longer exists.
                subscription.Status = SubscriptionStatus.Canceled;
                subscription.EndDate = now;
                subscription.CancelAtPeriodEnd = false;
                return true;
            }

            if (snapshot.Status is "active" or "trialing")
            {
                // Stripe says the subscription is live, so never revoke access because of a
                // missed webhook. Repair the local date from Stripe. When even Stripe has no
                // future period end, use a short local window so the next sweep verifies again
                // instead of granting a whole month or year blind.
                var wasTrial = subscription.Status == SubscriptionStatus.Trial;
                subscription.Status = snapshot.Status == "trialing"
                    ? SubscriptionStatus.Trial
                    : SubscriptionStatus.Active;
                subscription.TrialEndDate = snapshot.TrialEnd;
                subscription.CancelAtPeriodEnd = snapshot.CancelAtPeriodEnd;

                var periodEnd = snapshot.CurrentPeriodEnd is { } currentEnd && currentEnd > now
                    ? currentEnd
                    : now + SubscriptionTiming.RenewalGrace;

                if (subscription.EndDate is null || periodEnd > subscription.EndDate)
                    subscription.EndDate = periodEnd;

                if (wasTrial && subscription.Status == SubscriptionStatus.Active)
                    await MarkTrialFingerprintsConsumedForSubscriptionAsync(subscription, ct);

                return true;
            }

            if (snapshot.Status is "canceled" or "incomplete_expired" or "unpaid")
            {
                subscription.Status = snapshot.Status == "canceled"
                    ? SubscriptionStatus.Canceled
                    : SubscriptionStatus.Expired;
                subscription.EndDate = now;
                subscription.CancelAtPeriodEnd = false;
                return true;
            }

            // "past_due", "incomplete" or an unknown status: Stripe is still retrying, so keep
            // the row for the next sweep instead of revoking access permanently.
            return false;
        }

        subscription.Status = SubscriptionStatus.Expired;
        subscription.CancelAtPeriodEnd = false;
        return true;
    }

    public async Task<UserSubscriptionResponse?> GetCurrentUserSubscriptionAsync(Guid userId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        var subscription = await _db.UserSubscriptions
            .AsNoTracking()
            .Include(s => s.Plan)
            .Where(s => s.UserId == userId)
            .Where(SubscriptionQueries.IsActiveUser(cutoff))
            .FirstOrDefaultAsync(ct);

        if (subscription is null)
            return null;

        return new UserSubscriptionResponse(
            subscription.Id,
            subscription.PlanId,
            subscription.Plan.Name,
            subscription.Price,
            subscription.NextPrice,
            subscription.NextPriceEffectiveDate,
            subscription.BillingPeriod,
            subscription.StartDate,
            subscription.EndDate,
            subscription.Status,
            subscription.CancelAtPeriodEnd,
            subscription.TrialEndDate
        );
    }

    public async Task<CompanySubscriptionResponse?> GetCurrentCompanySubscriptionAsync(Guid companyId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        var subscription = await _db.CompanySubscriptions
            .AsNoTracking()
            .Include(s => s.Plan)
            .Where(s => s.CompanyId == companyId)
            .Where(SubscriptionQueries.IsActiveCompany(cutoff))
            .FirstOrDefaultAsync(ct);

        if (subscription is null)
            return null;

        return new CompanySubscriptionResponse(
            subscription.Id,
            subscription.PlanId,
            subscription.Plan.Name,
            subscription.Price,
            subscription.NextPrice,
            subscription.NextPriceEffectiveDate,
            subscription.BillingPeriod,
            subscription.MaxUsers,
            subscription.StartDate,
            subscription.EndDate,
            subscription.Status,
            subscription.CancelAtPeriodEnd,
            subscription.TrialEndDate
        );
    }

    public async Task CancelUserSubscriptionAsync(Guid userId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        var subscription = await _db.UserSubscriptions
            .FirstOrDefaultAsync(s => s.UserId == userId &&
                (s.Status == SubscriptionStatus.Trial || s.Status == SubscriptionStatus.Active), ct)
            ?? throw new InvalidOperationException("No active or trial subscription found.");

        await ApplyUserCancellationAsync(
            subscription, now, subscription.EndDate is not null && subscription.EndDate <= now, ct);
        await _db.SaveChangesAsync(ct);
    }

    private async Task ApplyUserCancellationAsync(
        UserSubscription subscription, DateTime now, bool periodEnded, CancellationToken ct)
    {
        if (subscription.StripeSubscriptionId is null)
        {
            // Legacy row without a Stripe subscription: just end it locally.
            subscription.Status = SubscriptionStatus.Canceled;
            subscription.EndDate = now;
            subscription.CancelAtPeriodEnd = false;
            return;
        }

        if (periodEnded)
        {
            var (keepCurrentPeriod, repairedEndDate, cancelImmediately) =
                await ResolveExpiredCancellationAsync(subscription.StripeSubscriptionId, now, ct);

            if (keepCurrentPeriod)
            {
                subscription.EndDate = repairedEndDate;
                subscription.CancelAtPeriodEnd = true;
                return;
            }

            if (cancelImmediately)
                await _paymentService.CancelSubscriptionImmediatelyAsync(subscription.StripeSubscriptionId, ct);

            subscription.Status = SubscriptionStatus.Canceled;
            subscription.EndDate = now;
            subscription.CancelAtPeriodEnd = false;
            return;
        }

        // Keep access until the end of the current period — only disable auto-renewal
        // (cancel_at_period_end). The deleted webhook flips this to Canceled.
        var scheduled = await _paymentService.CancelSubscriptionAtPeriodEndAsync(subscription.StripeSubscriptionId, ct);
        if (scheduled)
        {
            subscription.CancelAtPeriodEnd = true;
            return;
        }

        // Stripe already deleted the subscription before the webhook reached us, so end the
        // local row now instead of leaving an Active row that can never be cancelled.
        subscription.Status = SubscriptionStatus.Canceled;
        subscription.EndDate = now;
        subscription.CancelAtPeriodEnd = false;
    }

    /// <summary>
    /// The local period has ended, but Stripe may have renewed while the webhook was missed.
    /// Verify before cancelling so a paying customer never loses the period just paid for.
    /// </summary>
    private async Task<(bool KeepCurrentPeriod, DateTime? RepairedEndDate, bool CancelImmediately)>
        ResolveExpiredCancellationAsync(string stripeSubscriptionId, DateTime now, CancellationToken ct)
    {
        var snapshot = await _paymentService.GetSubscriptionSnapshotAsync(stripeSubscriptionId, ct);

        if (snapshot is not null && snapshot.Status is "active" or "trialing")
        {
            var scheduled = await _paymentService.CancelSubscriptionAtPeriodEndAsync(stripeSubscriptionId, ct);
            if (!scheduled)
                return (false, null, false);

            var periodEnd = snapshot.CurrentPeriodEnd is { } currentEnd && currentEnd > now
                ? currentEnd
                : snapshot.TrialEnd is { } trialEnd && trialEnd > now
                    ? trialEnd
                    : now + SubscriptionTiming.RenewalGrace;

            return (true, periodEnd, false);
        }

        // Stripe is not live. Stop any remaining billing unless it already ended the
        // subscription itself.
        var cancelImmediately = snapshot is not null &&
            snapshot.Status is not ("canceled" or "incomplete_expired");
        return (false, null, cancelImmediately);
    }

    public async Task CancelCompanySubscriptionAsync(Guid companyId, Guid actorId, CancellationToken ct = default)
    {
        var company = await _db.Companies
            .FirstOrDefaultAsync(c => c.Id == companyId, ct)
            ?? throw new KeyNotFoundException("Company not found.");

        if (company.OwnerId != actorId)
            throw new UnauthorizedAccessException("Only the company owner can manage subscriptions.");

        var now = DateTime.UtcNow;

        var subscription = await _db.CompanySubscriptions
            .FirstOrDefaultAsync(s => s.CompanyId == companyId &&
                (s.Status == SubscriptionStatus.Trial || s.Status == SubscriptionStatus.Active), ct)
            ?? throw new InvalidOperationException("No active or trial subscription found.");

        var periodEnded = subscription.EndDate is not null && subscription.EndDate <= now;

        if (subscription.StripeSubscriptionId is null)
        {
            // Legacy row without a Stripe subscription: just end it locally.
            subscription.Status = SubscriptionStatus.Canceled;
            subscription.EndDate = now;
            subscription.CancelAtPeriodEnd = false;
            await _db.SaveChangesAsync(ct);
            return;
        }

        if (periodEnded)
        {
            var (keepCurrentPeriod, repairedEndDate, cancelImmediately) =
                await ResolveExpiredCancellationAsync(subscription.StripeSubscriptionId, now, ct);

            if (keepCurrentPeriod)
            {
                subscription.EndDate = repairedEndDate;
                subscription.CancelAtPeriodEnd = true;
            }
            else
            {
                if (cancelImmediately)
                    await _paymentService.CancelSubscriptionImmediatelyAsync(subscription.StripeSubscriptionId, ct);

                subscription.Status = SubscriptionStatus.Canceled;
                subscription.EndDate = now;
                subscription.CancelAtPeriodEnd = false;
            }

            await _db.SaveChangesAsync(ct);
            return;
        }

        // Keep access until the end of the current period — only disable auto-renewal
        // (cancel_at_period_end). The deleted webhook flips this to Canceled.
        var scheduled = await _paymentService.CancelSubscriptionAtPeriodEndAsync(subscription.StripeSubscriptionId, ct);
        if (scheduled)
        {
            subscription.CancelAtPeriodEnd = true;
        }
        else
        {
            // Stripe already deleted the subscription before the webhook reached us, so end the
            // local row now instead of leaving an Active row that can never be cancelled.
            subscription.Status = SubscriptionStatus.Canceled;
            subscription.EndDate = now;
            subscription.CancelAtPeriodEnd = false;
        }

        await _db.SaveChangesAsync(ct);
    }

    public async Task ReactivateUserSubscriptionAsync(Guid userId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        var subscription = await _db.UserSubscriptions
            .Where(s => s.UserId == userId)
            .Where(SubscriptionQueries.IsActiveUser(cutoff))
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("No active subscription found.");

        if (!subscription.CancelAtPeriodEnd)
            throw new InvalidOperationException("This subscription is not scheduled to cancel.");

        // Removes cancel_at_period_end only — the subscription simply continues renewing.
        // No new invoice is created and the customer is not charged again.
        if (subscription.StripeSubscriptionId is not null)
        {
            try
            {
                await _paymentService.ReactivateSubscriptionAsync(subscription.StripeSubscriptionId, ct);
            }
            catch (InvalidOperationException)
            {
                // Stripe already deleted the subscription; keep the local row in sync.
                subscription.Status = SubscriptionStatus.Canceled;
                subscription.EndDate = now;
                subscription.CancelAtPeriodEnd = false;
                await _db.SaveChangesAsync(ct);
                throw;
            }
        }

        subscription.CancelAtPeriodEnd = false;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReactivateCompanySubscriptionAsync(Guid companyId, Guid actorId, CancellationToken ct = default)
    {
        var company = await _db.Companies
            .FirstOrDefaultAsync(c => c.Id == companyId, ct)
            ?? throw new KeyNotFoundException("Company not found.");

        if (company.OwnerId != actorId)
            throw new UnauthorizedAccessException("Only the company owner can manage subscriptions.");

        var now = DateTime.UtcNow;
        var cutoff = now - SubscriptionTiming.RenewalGrace;

        var subscription = await _db.CompanySubscriptions
            .Where(s => s.CompanyId == companyId)
            .Where(SubscriptionQueries.IsActiveCompany(cutoff))
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("No active subscription found.");

        if (!subscription.CancelAtPeriodEnd)
            throw new InvalidOperationException("This subscription is not scheduled to cancel.");

        // Removes cancel_at_period_end only — the subscription simply continues renewing.
        // No new invoice is created and the customer is not charged again.
        if (subscription.StripeSubscriptionId is not null)
        {
            try
            {
                await _paymentService.ReactivateSubscriptionAsync(subscription.StripeSubscriptionId, ct);
            }
            catch (InvalidOperationException)
            {
                // Stripe already deleted the subscription; keep the local row in sync.
                subscription.Status = SubscriptionStatus.Canceled;
                subscription.EndDate = now;
                subscription.CancelAtPeriodEnd = false;
                await _db.SaveChangesAsync(ct);
                throw;
            }
        }

        subscription.CancelAtPeriodEnd = false;
        await _db.SaveChangesAsync(ct);
    }

    private static (SubscriptionStatus Status, DateTime EndDate, DateTime? TrialEndDate) ResolveInitialSubscriptionState(
        BillingPeriod billingPeriod,
        int trialDays,
        DateTime now)
    {
        if (trialDays <= 0)
        {
            var endDate = billingPeriod == BillingPeriod.Monthly
                ? now.AddMonths(1)
                : now.AddYears(1);
            return (SubscriptionStatus.Active, endDate, null);
        }

        var trialEndDate = now.AddDays(trialDays);
        return (SubscriptionStatus.Trial, trialEndDate, trialEndDate);
    }

    private static int CalculateTrialDays(DateTime? trialEndDate, int defaultDays)
    {
        if (trialEndDate is null)
            return defaultDays;

        var now = DateTime.UtcNow;

        if (trialEndDate <= now)
            return 0;

        var remaining = (int)(trialEndDate.Value - now).TotalDays;
        return Math.Max(0, remaining);
    }

    /// <summary>
    /// Most restrictive trial length from the plan's configured days and durable card/email
    /// fingerprints. A null fingerprint TrialEndDate means the trial was already consumed/ended.
    /// </summary>
    private async Task<int> ResolveTrialDaysAsync(
        Guid userId,
        string? email,
        int planTrialDays,
        DateTime? subscriptionTrialEndDate,
        CancellationToken ct)
    {
        if (planTrialDays <= 0)
            return 0;

        var fromSubscription = CalculateTrialDays(subscriptionTrialEndDate, planTrialDays);

        var emailHash = email is not null ? HashEmail(email) : null;
        var fingerprintEnds = await _db.CardFingerprints
            .AsNoTracking()
            .Where(f => f.UserId == userId || (emailHash != null && f.EmailHash == emailHash))
            .Select(f => f.TrialEndDate)
            .ToListAsync(ct);

        if (fingerprintEnds.Count == 0)
            return fromSubscription;

        // Explicit null = trial already ended/consumed for this person
        if (fingerprintEnds.Any(d => d is null))
            return 0;

        var earliest = fingerprintEnds.Min();
        return Math.Min(fromSubscription, CalculateTrialDays(earliest, planTrialDays));
    }

    private static string HashEmail(string email)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>
    /// Stripe does not guarantee webhook ordering. Events older than the newest already applied
    /// event for the same subscription are ignored so a late delivery cannot roll state back.
    /// </summary>
    private static bool IsOlderThanLastApplied(DateTime? eventCreatedAt, DateTime? lastAppliedAt)
        => eventCreatedAt is not null && lastAppliedAt is not null && eventCreatedAt < lastAppliedAt;

    private async Task MarkTrialFingerprintsConsumedAsync(Guid userId, string? email, CancellationToken ct)
    {
        var emailHash = email is not null ? HashEmail(email) : null;
        var records = await _db.CardFingerprints
            .Where(f => f.UserId == userId || (emailHash != null && f.EmailHash == emailHash))
            .ToListAsync(ct);

        foreach (var record in records)
            record.TrialEndDate = null;
    }

    private Task MarkTrialFingerprintsConsumedForSubscriptionAsync(
        UserSubscription subscription, CancellationToken ct)
        => MarkTrialFingerprintsConsumedForUserAsync(subscription.UserId, ct);

    private Task MarkTrialFingerprintsConsumedForSubscriptionAsync(
        CompanySubscription subscription, CancellationToken ct)
        => MarkTrialFingerprintsConsumedForCompanyOwnerAsync(subscription.CompanyId, ct);

    private async Task MarkTrialFingerprintsConsumedForUserAsync(Guid userId, CancellationToken ct)
    {
        var email = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.Email)
            .FirstOrDefaultAsync(ct);

        await MarkTrialFingerprintsConsumedAsync(userId, email, ct);
    }

    private async Task MarkTrialFingerprintsConsumedForCompanyOwnerAsync(
        Guid companyId, CancellationToken ct)
    {
        var ownerId = await _db.Companies.AsNoTracking()
            .Where(c => c.Id == companyId)
            .Select(c => (Guid?)c.OwnerId)
            .FirstOrDefaultAsync(ct);

        if (ownerId is not null)
            await MarkTrialFingerprintsConsumedForUserAsync(ownerId.Value, ct);
    }

    private async Task HandleCheckoutCompletedAsync(PaymentWebhookEvent evt, CancellationToken ct)
    {
        if (!evt.Metadata.TryGetValue("userId", out var userIdRaw) ||
            !Guid.TryParse(userIdRaw, out var userId))
        {
            // Subscriptions created outside this app (for example directly in the Stripe
            // Dashboard) have no metadata. Ignore them instead of returning 500 forever and
            // burning Stripe's retry budget.
            _logger.LogWarning("Ignoring {Type} without a valid 'userId' in metadata.", evt.Type);
            return;
        }

        if (!evt.Metadata.TryGetValue("planId", out var planIdRaw) ||
            !Guid.TryParse(planIdRaw, out var planId))
        {
            _logger.LogWarning("Ignoring {Type} without a valid 'planId' in metadata.", evt.Type);
            return;
        }

        if (!evt.Metadata.TryGetValue("billingPeriod", out var billingRaw) ||
            !Enum.TryParse<BillingPeriod>(billingRaw, out var billingPeriod))
        {
            _logger.LogWarning("Ignoring {Type} without a valid 'billingPeriod' in metadata.", evt.Type);
            return;
        }

        var isCompany = evt.Metadata.TryGetValue("isCompany", out var isCompanyRaw) &&
            bool.TryParse(isCompanyRaw, out var isCompanyParsed) && isCompanyParsed;

        var trialDays = evt.Metadata.TryGetValue("trialDays", out var trialRaw) &&
            int.TryParse(trialRaw, out var trialDaysParsed) ? trialDaysParsed : DefaultTrialDays;

        var now = DateTime.UtcNow;

        var user = await _db.Users.FindAsync([userId], ct);
        if (user is not null && evt.StripeCustomerId is not null)
        {
            user.StripeCustomerId = evt.StripeCustomerId;
        }

        var stripeSubscriptionId = evt.StripeSubscriptionId;
        if (stripeSubscriptionId is null)
        {
            _logger.LogWarning(
                "Ignoring {Type} without a Stripe subscription id for customer {CustomerId}.",
                evt.Type, evt.StripeCustomerId ?? "(unknown)");
            return;
        }

        var existingUserSubscription = await _db.UserSubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == stripeSubscriptionId, ct);

        var existingCompanySubscription = existingUserSubscription is null
            ? await _db.CompanySubscriptions
                .FirstOrDefaultAsync(s => s.StripeSubscriptionId == stripeSubscriptionId, ct)
            : null;

        if (existingUserSubscription is not null || existingCompanySubscription is not null)
        {
            var lastAppliedAt = existingUserSubscription?.LastStripeEventAt
                ?? existingCompanySubscription?.LastStripeEventAt;

            if (IsOlderThanLastApplied(evt.EventCreatedAt, lastAppliedAt))
            {
                _logger.LogInformation(
                    "Ignoring stale {Type} for subscription {SubscriptionId}.",
                    evt.Type, stripeSubscriptionId);
                return;
            }

            // Duplicate delivery (confirm + webhook, or a retried event). The subscription row
            // already exists, but trial fingerprint tracking must still run when the first
            // delivery happened before Stripe attached a payment method.
            await TrackTrialFingerprintAsync(
                evt, user, userId, billingPeriod, trialDays, stripeSubscriptionId,
                existingUserSubscription, existingCompanySubscription, ct);
            await _db.SaveChangesAsync(ct);
            return;
        }

        UserSubscription? userSubRef = null;
        CompanySubscription? companySubRef = null;

        if (isCompany)
        {
            if (!evt.Metadata.TryGetValue("companyId", out var companyIdRaw) ||
                !Guid.TryParse(companyIdRaw, out var companyId))
            {
                _logger.LogWarning("Ignoring company {Type} without a valid 'companyId' in metadata.", evt.Type);
                return;
            }
            var existing = await _db.CompanySubscriptions
                .FirstOrDefaultAsync(s => s.CompanyId == companyId, ct);

            var (status, endDate, trialEndDate) = ResolveInitialSubscriptionState(billingPeriod, trialDays, now);

            if (existing is not null)
            {
                var plan = await _db.SubscriptionPlans.FindAsync([planId], ct);
                existing.PlanId = planId;
                existing.Price = plan is not null
                    ? (billingPeriod == BillingPeriod.Monthly ? plan.MonthlyPrice : plan.YearlyPrice)
                    : 0;
                existing.BillingPeriod = billingPeriod;
                existing.MaxUsers = plan?.MaxUsers;
                existing.StartDate = now;
                existing.EndDate = endDate;
                existing.Status = status;
                existing.CancelAtPeriodEnd = false;
                existing.StripeSubscriptionId = stripeSubscriptionId;
                existing.TrialEndDate = trialEndDate;
                existing.LastStripeEventAt = evt.EventCreatedAt ?? existing.LastStripeEventAt;
                companySubRef = existing;
            }
            else
            {
                var plan = await _db.SubscriptionPlans.FindAsync([planId], ct);
                companySubRef = new CompanySubscription
                {
                    Id = Guid.NewGuid(),
                    CompanyId = companyId,
                    PlanId = planId,
                    Price = plan is not null
                        ? (billingPeriod == BillingPeriod.Monthly ? plan.MonthlyPrice : plan.YearlyPrice)
                        : 0,
                    BillingPeriod = billingPeriod,
                    MaxUsers = plan?.MaxUsers,
                    StartDate = now,
                    EndDate = endDate,
                    Status = status,
                    StripeSubscriptionId = stripeSubscriptionId,
                    TrialEndDate = trialEndDate,
                    LastStripeEventAt = evt.EventCreatedAt
                };
                _db.CompanySubscriptions.Add(companySubRef);
            }
        }
        else
        {
            var existing = await _db.UserSubscriptions
                .FirstOrDefaultAsync(s => s.UserId == userId, ct);

            var (status, endDate, trialEndDate) = ResolveInitialSubscriptionState(billingPeriod, trialDays, now);

            if (existing is not null)
            {
                var plan = await _db.SubscriptionPlans.FindAsync([planId], ct);
                existing.PlanId = planId;
                existing.Price = plan is not null
                    ? (billingPeriod == BillingPeriod.Monthly ? plan.MonthlyPrice : plan.YearlyPrice)
                    : 0;
                existing.BillingPeriod = billingPeriod;
                existing.StartDate = now;
                existing.EndDate = endDate;
                existing.Status = status;
                existing.CancelAtPeriodEnd = false;
                existing.StripeSubscriptionId = stripeSubscriptionId;
                existing.TrialEndDate = trialEndDate;
                existing.LastStripeEventAt = evt.EventCreatedAt ?? existing.LastStripeEventAt;
                userSubRef = existing;
            }
            else
            {
                var plan = await _db.SubscriptionPlans.FindAsync([planId], ct);
                userSubRef = new UserSubscription
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    PlanId = planId,
                    Price = plan is not null
                        ? (billingPeriod == BillingPeriod.Monthly ? plan.MonthlyPrice : plan.YearlyPrice)
                        : 0,
                    BillingPeriod = billingPeriod,
                    StartDate = now,
                    EndDate = endDate,
                    Status = status,
                    StripeSubscriptionId = stripeSubscriptionId,
                    TrialEndDate = trialEndDate,
                    LastStripeEventAt = evt.EventCreatedAt
                };
                _db.UserSubscriptions.Add(userSubRef);
            }
        }

        if (isCompany)
        {
            // The company subscription is now confirmed, so the owner's leftover individual
            // subscription can be ended. Doing it here (instead of when the checkout session is
            // created) means an abandoned Stripe checkout never strips paid access.
            await CancelIndividualSubscriptionForCompanyUpgradeAsync(userId, now, ct);
        }

        if (user is not null)
        {
            var plan = await _db.SubscriptionPlans.FindAsync([planId], ct);
            if (plan is not null && user.UserType != plan.UserType)
                user.UserType = plan.UserType;
        }

        await TrackTrialFingerprintAsync(evt, user, userId, billingPeriod, trialDays, stripeSubscriptionId, userSubRef, companySubRef, ct);

        await _db.SaveChangesAsync(ct);
    }

    private async Task CancelIndividualSubscriptionForCompanyUpgradeAsync(Guid userId, DateTime now, CancellationToken ct)
    {
        var individual = await _db.UserSubscriptions
            .Where(s => s.UserId == userId)
            .Where(SubscriptionQueries.IsActiveUser(now))
            .FirstOrDefaultAsync(ct);

        if (individual is null)
            return;

        // Unused individual time becomes a Stripe customer credit applied to the next invoice.
        individual.Status = SubscriptionStatus.Canceled;
        individual.EndDate = now;
        individual.CancelAtPeriodEnd = false;

        if (individual.StripeSubscriptionId is not null)
            await _paymentService.CancelSubscriptionWithProrationAsync(individual.StripeSubscriptionId, ct);
    }

    private async Task TrackTrialFingerprintAsync(
        PaymentWebhookEvent evt,
        User? user,
        Guid userId,
        BillingPeriod billingPeriod,
        int trialDays,
        string stripeSubscriptionId,
        UserSubscription? userSubRef,
        CompanySubscription? companySubRef,
        CancellationToken ct)
    {
        // Track card fingerprint to prevent trial abuse across accounts.
        // Match existing rows BEFORE insert, correct the subscription, then persist
        // only the corrected TrialEndDate (never store the pre-correction full trial).
        // No trial = nothing to abuse, so fingerprint tracking is skipped entirely.
        if (trialDays > 0 && evt.StripeSubscriptionId is not null)
        {
            var fingerprint = await _paymentService.GetPaymentMethodFingerprintBySubscriptionAsync(evt.StripeSubscriptionId, ct);

            if (fingerprint is not null)
            {
                var userEmailHash = user?.Email is not null ? HashEmail(user.Email) : null;
                var matchingFingerprints = await _db.CardFingerprints
                    .Where(f => f.Fingerprint == fingerprint)
                    .ToListAsync(ct);

                var samePersonRecords = matchingFingerprints
                    .Where(f => f.UserId == userId
                        || (userEmailHash is not null && f.UserId == null && f.EmailHash == userEmailHash))
                    .ToList();

                DateTime? correctedTrialEndDate = userSubRef?.TrialEndDate ?? companySubRef?.TrialEndDate;

                // Only a row that is still on trial may have its trial dates adjusted. On a
                // duplicate event for a row that already converted to paid, the fingerprint must
                // simply record that the trial was consumed.
                var canAdjustTrialDates = userSubRef?.Status == SubscriptionStatus.Trial
                    || companySubRef?.Status == SubscriptionStatus.Trial;

                if (matchingFingerprints.Count > 0)
                {
                    var datedEnds = samePersonRecords
                        .Where(f => f.TrialEndDate is not null)
                        .Select(f => f.TrialEndDate!.Value)
                        .ToList();
                    var earliestSamePersonEnd = datedEnds.Count > 0 ? datedEnds.Min() : (DateTime?)null;
                    var trialAlreadyConsumed = samePersonRecords.Any(f => f.TrialEndDate is null);
                    var canResume = samePersonRecords.Count > 0
                        && !trialAlreadyConsumed
                        && earliestSamePersonEnd is not null
                        && earliestSamePersonEnd > DateTime.UtcNow;

                    if (canResume && canAdjustTrialDates)
                    {
                        // Same person returning with active trial — resume earliest remaining end
                        await _paymentService.UpdateSubscriptionTrialEndAsync(
                            stripeSubscriptionId, earliestSamePersonEnd!.Value, ct);

                        correctedTrialEndDate = earliestSamePersonEnd;

                        if (userSubRef is not null)
                        {
                            userSubRef.TrialEndDate = earliestSamePersonEnd;
                            userSubRef.EndDate = earliestSamePersonEnd;
                        }
                        else if (companySubRef is not null)
                        {
                            companySubRef.TrialEndDate = earliestSamePersonEnd;
                            companySubRef.EndDate = earliestSamePersonEnd;
                        }
                    }
                    else
                    {
                        correctedTrialEndDate = null;

                        if (canAdjustTrialDates)
                        {
                            // Different person, consumed trial, or expired trial — end immediately
                            await _paymentService.EndTrialImmediatelyAsync(evt.StripeSubscriptionId!, ct);

                            var renewalDate = DateTime.UtcNow.AddMonths(1);
                            if (billingPeriod == BillingPeriod.Yearly)
                                renewalDate = DateTime.UtcNow.AddYears(1);

                            if (companySubRef is not null)
                            {
                                companySubRef.Status = SubscriptionStatus.Active;
                                companySubRef.EndDate = renewalDate;
                                companySubRef.TrialEndDate = null;
                            }
                            else if (userSubRef is not null)
                            {
                                userSubRef.Status = SubscriptionStatus.Active;
                                userSubRef.EndDate = renewalDate;
                                userSubRef.TrialEndDate = null;
                            }
                        }
                    }

                    // Keep all same-person fingerprint evidence consistent (no poisoned full dates)
                    foreach (var record in samePersonRecords)
                        record.TrialEndDate = correctedTrialEndDate;
                }

                var existingForUser = matchingFingerprints.Find(f => f.UserId == userId);
                if (existingForUser is not null)
                {
                    existingForUser.TrialEndDate = correctedTrialEndDate;
                    existingForUser.EmailHash = userEmailHash ?? existingForUser.EmailHash;
                    existingForUser.StripePaymentMethodId = evt.StripeSubscriptionId;
                }
                else
                {
                    _db.CardFingerprints.Add(new CardFingerprint
                    {
                        Id = Guid.NewGuid(),
                        Fingerprint = fingerprint,
                        UserId = userId,
                        EmailHash = userEmailHash,
                        TrialEndDate = correctedTrialEndDate,
                        StripePaymentMethodId = evt.StripeSubscriptionId
                    });
                }
            }
        }
    }

    private async Task HandleInvoicePaidAsync(PaymentWebhookEvent evt, CancellationToken ct)
    {
        if (evt.StripeSubscriptionId is null)
        {
            _logger.LogWarning(
                "invoice.paid webhook had no subscription id (customer {CustomerId}); the local period could not be advanced. Check the Stripe webhook endpoint API version.",
                evt.StripeCustomerId ?? "(unknown)");
            return;
        }

        var now = DateTime.UtcNow;

        var userSub = await _db.UserSubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == evt.StripeSubscriptionId, ct);

        if (userSub is not null)
        {
            if (IsOlderThanLastApplied(evt.EventCreatedAt, userSub.LastStripeEventAt))
                return;

            if (userSub.Status is SubscriptionStatus.Canceled or SubscriptionStatus.Expired)
                return;

            // Stripe creates a 0-amount invoice when a trial starts. It must not be treated as
            // the payment that converts the trial.
            if (userSub.Status == SubscriptionStatus.Trial && IsFreeTrialStartInvoice(evt))
            {
                userSub.LastStripeEventAt = evt.EventCreatedAt ?? userSub.LastStripeEventAt;
                await _db.SaveChangesAsync(ct);
                return;
            }

            var wasTrial = userSub.Status == SubscriptionStatus.Trial;
            if (wasTrial)
            {
                userSub.Status = SubscriptionStatus.Active;
                userSub.TrialEndDate = null;
            }

            userSub.EndDate = ResolvePaidPeriodEnd(userSub.EndDate, evt.CurrentPeriodEnd, userSub.BillingPeriod, now);

            ApplyPendingPriceChange(userSub);

            if (wasTrial)
                await MarkTrialFingerprintsConsumedForSubscriptionAsync(userSub, ct);

            userSub.LastStripeEventAt = evt.EventCreatedAt ?? userSub.LastStripeEventAt;
            await _db.SaveChangesAsync(ct);
            return;
        }

        var companySub = await _db.CompanySubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == evt.StripeSubscriptionId, ct);

        if (companySub is not null)
        {
            if (IsOlderThanLastApplied(evt.EventCreatedAt, companySub.LastStripeEventAt))
                return;

            if (companySub.Status is SubscriptionStatus.Canceled or SubscriptionStatus.Expired)
                return;

            // See the user-subscription branch: a 0-amount trial-start invoice is not a payment.
            if (companySub.Status == SubscriptionStatus.Trial && IsFreeTrialStartInvoice(evt))
            {
                companySub.LastStripeEventAt = evt.EventCreatedAt ?? companySub.LastStripeEventAt;
                await _db.SaveChangesAsync(ct);
                return;
            }

            var wasTrial = companySub.Status == SubscriptionStatus.Trial;
            if (wasTrial)
            {
                companySub.Status = SubscriptionStatus.Active;
                companySub.TrialEndDate = null;
            }

            companySub.EndDate = ResolvePaidPeriodEnd(companySub.EndDate, evt.CurrentPeriodEnd, companySub.BillingPeriod, now);

            ApplyPendingPriceChange(companySub);

            if (wasTrial)
                await MarkTrialFingerprintsConsumedForSubscriptionAsync(companySub, ct);

            companySub.LastStripeEventAt = evt.EventCreatedAt ?? companySub.LastStripeEventAt;
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Stripe generates a 0-amount invoice when a trial starts (`billing_reason` is
    /// <c>subscription_create</c>). It is auto-paid, but it is not a real payment.
    /// </summary>
    private static bool IsFreeTrialStartInvoice(PaymentWebhookEvent evt)
        => string.Equals(evt.BillingReason, "subscription_create", StringComparison.Ordinal)
           && (evt.AmountPaid ?? 0) <= 0;

    /// <summary>
    /// Uses Stripe's own period end when the invoice carries it. Events can arrive out of order,
    /// so a stale or older period never moves the local end date.
    /// </summary>
    private static DateTime ResolvePaidPeriodEnd(
        DateTime? currentEndDate,
        DateTime? stripePeriodEnd,
        BillingPeriod billingPeriod,
        DateTime now)
    {
        if (stripePeriodEnd is not null)
        {
            // Late/duplicate event for a period that is already over: leave dates untouched.
            if (stripePeriodEnd <= now)
                return currentEndDate ?? stripePeriodEnd.Value;

            return currentEndDate is not null && currentEndDate > stripePeriodEnd
                ? currentEndDate.Value
                : stripePeriodEnd.Value;
        }

        // No period in the payload (older webhook shape): fall back to a full local period.
        var fallback = billingPeriod == BillingPeriod.Monthly ? now.AddMonths(1) : now.AddYears(1);
        return currentEndDate is not null && currentEndDate > fallback ? currentEndDate.Value : fallback;
    }

    private void HandleInvoicePaymentFailed(PaymentWebhookEvent evt)
    {
        // Access is intentionally not revoked on the first failed charge: Stripe retries and the
        // reconciliation sweep expires the row once the paid period is really over. Log loudly so
        // dunning problems are visible instead of silently ignored.
        _logger.LogWarning(
            "Stripe reported a failed payment for subscription {StripeSubscriptionId}; access is kept until the paid period ends.",
            evt.StripeSubscriptionId ?? "(unknown)");
    }

    private async Task HandleSubscriptionUpdatedAsync(PaymentWebhookEvent evt, CancellationToken ct)
    {
        if (evt.StripeSubscriptionId is null)
        {
            _logger.LogWarning("customer.subscription.updated webhook had no subscription id.");
            return;
        }

        if (string.IsNullOrWhiteSpace(evt.StripeStatus))
            return;

        // This event is the authoritative source for period end, cancel_at_period_end and the
        // Stripe status. invoice.paid alone is not enough: with an older webhook endpoint API
        // version its payload may not even carry the subscription id.
        var now = DateTime.UtcNow;

        var userSub = await _db.UserSubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == evt.StripeSubscriptionId, ct);

        if (userSub is not null)
        {
            if (IsOlderThanLastApplied(evt.EventCreatedAt, userSub.LastStripeEventAt))
                return;

            await ApplyStripeStateAsync(userSub, evt, now, ct);
            userSub.LastStripeEventAt = evt.EventCreatedAt ?? userSub.LastStripeEventAt;
            await _db.SaveChangesAsync(ct);
            return;
        }

        var companySub = await _db.CompanySubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == evt.StripeSubscriptionId, ct);

        if (companySub is not null)
        {
            if (IsOlderThanLastApplied(evt.EventCreatedAt, companySub.LastStripeEventAt))
                return;

            await ApplyStripeStateAsync(companySub, evt, now, ct);
            companySub.LastStripeEventAt = evt.EventCreatedAt ?? companySub.LastStripeEventAt;
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task ApplyStripeStateAsync(UserSubscription sub, PaymentWebhookEvent evt, DateTime now, CancellationToken ct)
    {
        var wasTrial = sub.Status == SubscriptionStatus.Trial;

        switch (evt.StripeStatus)
        {
            case "trialing":
                sub.Status = SubscriptionStatus.Trial;
                sub.TrialEndDate = evt.TrialEnd ?? evt.CurrentPeriodEnd ?? sub.TrialEndDate;
                break;

            case "active":
                if (wasTrial)
                {
                    sub.Status = SubscriptionStatus.Active;
                    sub.TrialEndDate = null;
                }
                else if (sub.Status == SubscriptionStatus.Expired)
                {
                    // Stripe says the subscription is live, so the local row was ended by
                    // mistake (for example a race with the expiry sweep). Trust Stripe.
                    sub.Status = SubscriptionStatus.Active;
                }
                break;

            case "paused":
                // A paused subscription is not billed; revoke access until it resumes.
                sub.Status = SubscriptionStatus.Expired;
                sub.CancelAtPeriodEnd = false;
                return;

            case "canceled":
            case "incomplete_expired":
                sub.Status = SubscriptionStatus.Canceled;
                sub.EndDate = now;
                sub.CancelAtPeriodEnd = false;
                return;
        }

        var converted = wasTrial && sub.Status == SubscriptionStatus.Active;

        if (converted)
        {
            sub.EndDate = evt.CurrentPeriodEnd is not null && evt.CurrentPeriodEnd > now
                ? evt.CurrentPeriodEnd.Value
                : sub.BillingPeriod == BillingPeriod.Monthly ? now.AddMonths(1) : now.AddYears(1);

            await MarkTrialFingerprintsConsumedForSubscriptionAsync(sub, ct);
        }
        else if (evt.CurrentPeriodEnd is not null && (sub.EndDate is null || evt.CurrentPeriodEnd > sub.EndDate))
        {
            sub.EndDate = evt.CurrentPeriodEnd.Value;
        }

        if (evt.CancelAtPeriodEnd is not null)
            sub.CancelAtPeriodEnd = evt.CancelAtPeriodEnd.Value;
    }

    private async Task ApplyStripeStateAsync(CompanySubscription sub, PaymentWebhookEvent evt, DateTime now, CancellationToken ct)
    {
        var wasTrial = sub.Status == SubscriptionStatus.Trial;

        switch (evt.StripeStatus)
        {
            case "trialing":
                sub.Status = SubscriptionStatus.Trial;
                sub.TrialEndDate = evt.TrialEnd ?? evt.CurrentPeriodEnd ?? sub.TrialEndDate;
                break;

            case "active":
                if (wasTrial)
                {
                    sub.Status = SubscriptionStatus.Active;
                    sub.TrialEndDate = null;
                }
                else if (sub.Status == SubscriptionStatus.Expired)
                {
                    // Stripe says the subscription is live, so the local row was ended by
                    // mistake (for example a race with the expiry sweep). Trust Stripe.
                    sub.Status = SubscriptionStatus.Active;
                }
                break;

            case "paused":
                // A paused subscription is not billed; revoke access until it resumes.
                sub.Status = SubscriptionStatus.Expired;
                sub.CancelAtPeriodEnd = false;
                return;

            case "canceled":
            case "incomplete_expired":
                sub.Status = SubscriptionStatus.Canceled;
                sub.EndDate = now;
                sub.CancelAtPeriodEnd = false;
                return;
        }

        var converted = wasTrial && sub.Status == SubscriptionStatus.Active;

        if (converted)
        {
            sub.EndDate = evt.CurrentPeriodEnd is not null && evt.CurrentPeriodEnd > now
                ? evt.CurrentPeriodEnd.Value
                : sub.BillingPeriod == BillingPeriod.Monthly ? now.AddMonths(1) : now.AddYears(1);

            await MarkTrialFingerprintsConsumedForSubscriptionAsync(sub, ct);
        }
        else if (evt.CurrentPeriodEnd is not null && (sub.EndDate is null || evt.CurrentPeriodEnd > sub.EndDate))
        {
            sub.EndDate = evt.CurrentPeriodEnd.Value;
        }

        if (evt.CancelAtPeriodEnd is not null)
            sub.CancelAtPeriodEnd = evt.CancelAtPeriodEnd.Value;
    }

    private static void ApplyPendingPriceChange(UserSubscription subscription)
    {
        if (subscription.NextPrice is not null)
        {
            subscription.Price = subscription.NextPrice.Value;
            subscription.NextPrice = null;
            subscription.NextPriceEffectiveDate = null;
        }
    }

    private static void ApplyPendingPriceChange(CompanySubscription subscription)
    {
        if (subscription.NextPrice is not null)
        {
            subscription.Price = subscription.NextPrice.Value;
            subscription.NextPrice = null;
            subscription.NextPriceEffectiveDate = null;
        }
    }

    private async Task HandleSubscriptionDeletedAsync(PaymentWebhookEvent evt, CancellationToken ct)
    {
        if (evt.StripeSubscriptionId is null)
            return;

        var now = DateTime.UtcNow;

        var userSub = await _db.UserSubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == evt.StripeSubscriptionId, ct);

        if (userSub is not null)
        {
            if (IsOlderThanLastApplied(evt.EventCreatedAt, userSub.LastStripeEventAt))
                return;

            userSub.Status = SubscriptionStatus.Canceled;
            userSub.EndDate = now;
            userSub.CancelAtPeriodEnd = false;
            userSub.LastStripeEventAt = evt.EventCreatedAt ?? userSub.LastStripeEventAt;
            await _db.SaveChangesAsync(ct);
            return;
        }

        var companySub = await _db.CompanySubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == evt.StripeSubscriptionId, ct);

        if (companySub is not null)
        {
            if (IsOlderThanLastApplied(evt.EventCreatedAt, companySub.LastStripeEventAt))
                return;

            companySub.Status = SubscriptionStatus.Canceled;
            companySub.EndDate = now;
            companySub.CancelAtPeriodEnd = false;
            companySub.LastStripeEventAt = evt.EventCreatedAt ?? companySub.LastStripeEventAt;
            await _db.SaveChangesAsync(ct);
        }
    }
}
