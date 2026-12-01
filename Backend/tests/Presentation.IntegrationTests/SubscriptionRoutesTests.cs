using System.Net;
using System.Net.Http.Json;
using Application.Common;
using Application.DTos.Request;
using Application.DTos.Response;
using Domain.Enums;
using FluentAssertions;

namespace Presentation.IntegrationTests;

[Collection("Api")]
public sealed class SubscriptionRoutesTests
{
    private readonly ApiFactory _factory;

    public SubscriptionRoutesTests(ApiFactory factory) => _factory = factory;

    private HttpClient CreateClient() => _factory.CreateClient(new() { AllowAutoRedirect = false });

    [Fact]
    public async Task Plans_are_public()
    {
        var client = CreateClient();
        var plans = await client.GetAsync("/api/subscriptions/plans");
        plans.StatusCode.Should().Be(HttpStatusCode.OK);
        var list = await plans.ReadJsonAsync<List<SubscriptionPlanResponse>>();
        list.Should().NotBeEmpty();

        var plan = list.First(p => p.UserType == UserType.Individual);
        var byId = await client.GetAsync($"/api/subscriptions/plans/{plan.Id}");
        byId.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task User_checkout_confirm_has_active_current_and_cancel()
    {
        var client = CreateClient();
        var email = $"sub_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        checkout.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();

        var confirm = await client.PostAsJsonAsync("/api/subscriptions/confirm",
            new ConfirmCheckoutRequest(session.SessionId));
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);

        var hasActive = await client.GetAsync("/api/subscriptions/has-active");
        hasActive.StatusCode.Should().Be(HttpStatusCode.OK);
        (await hasActive.ReadJsonAsync<HasActiveSubscriptionResponse>()).HasActiveSubscription.Should().BeTrue();

        var current = await client.GetAsync("/api/subscriptions/current");
        current.StatusCode.Should().Be(HttpStatusCode.OK);

        var cancel = await client.PostAsync("/api/subscriptions/cancel", null);
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Company_checkout_confirm_current_has_active_and_cancel()
    {
        var client = CreateClient();
        var email = $"cosub_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);

        var companyResp = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest($"SubCo-{Guid.NewGuid():N}"));
        companyResp.EnsureSuccessStatusCode();
        var company = await companyResp.ReadJsonAsync<CompanyResponse>();

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=1")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Company);

        var checkout = await client.PostAsJsonAsync($"/api/subscriptions/company/{company.Id}/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        checkout.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();

        var confirm = await client.PostAsJsonAsync("/api/subscriptions/confirm",
            new ConfirmCheckoutRequest(session.SessionId));
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);

        var hasActive = await client.GetAsync($"/api/subscriptions/company/{company.Id}/has-active");
        hasActive.StatusCode.Should().Be(HttpStatusCode.OK);

        var current = await client.GetAsync($"/api/subscriptions/company/{company.Id}/current");
        current.StatusCode.Should().Be(HttpStatusCode.OK);

        var cancel = await client.PostAsync($"/api/subscriptions/company/{company.Id}/cancel", null);
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Upgrade_to_company_returns_checkout()
    {
        var client = CreateClient();
        var email = $"upg_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var companyPlan = plans.First(p => p.UserType == UserType.Company);

        var upgrade = await client.PostAsJsonAsync("/api/subscriptions/upgrade-to-company",
            new UpgradeToCompanyRequest($"UpCo-{Guid.NewGuid():N}", companyPlan.Id, BillingPeriod.Monthly,
                "http://localhost/ok", "http://localhost/cancel"));
        upgrade.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Upgrade_cancels_individual_sub_with_proration_credit()
    {
        var client = CreateClient();
        var email = $"uppr_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var individualPlan = plans.First(p => p.UserType == UserType.Individual);
        var companyPlan = plans.First(p => p.UserType == UserType.Company);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(individualPlan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Trial ends -> active (a paid individual subscription)
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        _factory.FakePayments.QueueInvoicePaid(stripeSubId!);
        using (var invoiceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"invoice-paid:{stripeSubId}"),
               })
        {
            invoiceRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(invoiceRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var upgrade = await client.PostAsJsonAsync("/api/subscriptions/upgrade-to-company",
            new UpgradeToCompanyRequest($"UpCo-{Guid.NewGuid():N}", companyPlan.Id, BillingPeriod.Monthly,
                "http://localhost/ok", "http://localhost/cancel"));
        upgrade.StatusCode.Should().Be(HttpStatusCode.OK);

        // Abandoning the Stripe checkout must not strip the paid individual plan.
        var (statusBeforeConfirm, _) = await _factory.GetUserSubscriptionStateAsync(userId);
        statusBeforeConfirm.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        _factory.FakePayments.ProratedCancels.Should().NotContain(stripeSubId);

        // Confirming the company checkout switches plans and credits the unused individual time.
        var companySession = await upgrade.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(companySession.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // The individual sub is canceled with a proration credit (no throwaway), flag cleared
        var (status, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionStateAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Canceled);
        cancelAtPeriodEnd.Should().BeFalse();
        _factory.FakePayments.ProratedCancels.Should().Contain(stripeSubId);
    }

    [Fact]
    public async Task Used_individual_trial_means_no_new_company_trial()
    {
        var client = CreateClient();
        var email = $"notrial_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var individualPlan = plans.First(p => p.UserType == UserType.Individual);
        var companyPlan = plans.First(p => p.UserType == UserType.Company);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(individualPlan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Consume the individual trial (invoice paid -> fingerprint nulled)
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        _factory.FakePayments.QueueInvoicePaid(stripeSubId!);
        using (var invoiceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"invoice-paid:{stripeSubId}"),
               })
        {
            invoiceRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(invoiceRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var trialDaysBefore = _factory.FakePayments.RecordedTrialDays.Count;
        var upgrade = await client.PostAsJsonAsync("/api/subscriptions/upgrade-to-company",
            new UpgradeToCompanyRequest($"UpCo-{Guid.NewGuid():N}", companyPlan.Id, BillingPeriod.Monthly,
                "http://localhost/ok", "http://localhost/cancel"));
        upgrade.StatusCode.Should().Be(HttpStatusCode.OK);

        // The company checkout offers no trial — the individual one was already used
        _factory.FakePayments.RecordedTrialDays.Should().HaveCount(trialDaysBefore + 1);
        _factory.FakePayments.RecordedTrialDays.Last().Should().Be(0);

        var companySession = await upgrade.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(companySession.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Admin_cannot_start_user_checkout()
    {
        var client = CreateClient();
        var email = $"admin_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        await _factory.EnsureAdminRoleAsync(email);
        await client.LoginAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        checkout.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_cannot_start_company_checkout()
    {
        var client = CreateClient();
        var email = $"admin_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        await _factory.EnsureAdminRoleAsync(email);
        await client.LoginAsync(email);

        var companyResp = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest($"AdminCo-{Guid.NewGuid():N}"));
        companyResp.EnsureSuccessStatusCode();
        var company = await companyResp.ReadJsonAsync<CompanyResponse>();

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=1")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Company);

        var checkout = await client.PostAsJsonAsync($"/api/subscriptions/company/{company.Id}/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        checkout.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_cannot_upgrade_to_company()
    {
        var client = CreateClient();
        var email = $"admin_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        await _factory.EnsureAdminRoleAsync(email);
        await client.LoginAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=1")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Company);

        var upgrade = await client.PostAsJsonAsync("/api/subscriptions/upgrade-to-company",
            new UpgradeToCompanyRequest($"AdminUpCo-{Guid.NewGuid():N}", plan.Id, BillingPeriod.Monthly,
                "http://localhost/ok", "http://localhost/cancel"));
        upgrade.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Stripe_webhook_invalid_signature_returns_400()
    {
        var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent("{}"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "bad-signature");

        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Stripe_webhook_valid_signature_completes()
    {
        var client = CreateClient();
        var email = $"wh_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent(session.SessionId),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Subscription_updated_webhook_flips_trial_to_active()
    {
        var client = CreateClient();
        var email = $"su_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);
        await _factory.SeedSubscriptionForPlanAsync(userId, plan.Id, "sub_trial");
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        stripeSubId.Should().NotBeNullOrEmpty();

        _factory.FakePayments.QueueSubscriptionUpdated(stripeSubId, "active");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent($"subscription-updated:{stripeSubId}"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        await client.LoginAsync(email);
        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        current.TrialEndDate.Should().BeNull();
    }

    [Fact]
    public async Task Invoice_paid_webhook_applies_pending_price_change()
    {
        var client = CreateClient();
        var email = $"ip_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);
        await _factory.SeedSubscriptionForPlanAsync(userId, plan.Id, "sub_price");
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        stripeSubId.Should().NotBeNullOrEmpty();

        await _factory.SetNextPriceAsync(userId, 42.99m);

        _factory.FakePayments.QueueInvoicePaid(stripeSubId);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent($"invoice-paid:{stripeSubId}"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        await client.LoginAsync(email);
        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Price.Should().Be(42.99m);
        current.NextPrice.Should().BeNull();
        current.NextPriceEffectiveDate.Should().BeNull();
    }

    [Fact]
    public async Task Moderator_cannot_start_user_checkout()
    {
        var client = CreateClient();
        var email = $"mod_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        await _factory.EnsureModeratorRoleAsync(email);
        await client.LoginAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        checkout.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Checkout_with_trial_off_creates_active_subscription()
    {
        var adminClient = CreateClient();
        var adminEmail = $"admin_{Guid.NewGuid():N}@example.com";
        await adminClient.RegisterAndLoginAsync(adminEmail);
        await _factory.EnsureSoleAdminRoleAsync(adminEmail);
        await adminClient.LoginAsync(adminEmail);

        var create = await adminClient.PostAsJsonAsync("/api/admin/subscription-plans",
            new CreateSubscriptionPlanRequest(
                $"Plan-{Guid.NewGuid():N}", "No trial plan", UserType.Individual, 9.99m, 99.99m, null, null, null, 0));
        create.EnsureSuccessStatusCode();
        var plan = await create.ReadJsonAsync<AdminSubscriptionPlanResponse>();

        var client = CreateClient();
        var email = $"nt_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        checkout.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();

        var confirm = await client.PostAsJsonAsync("/api/subscriptions/confirm",
            new ConfirmCheckoutRequest(session.SessionId));
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);

        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        current.TrialEndDate.Should().BeNull();
        current.EndDate.Should().NotBeNull();
    }

    [Fact]
    public async Task Checkout_with_trial_days_creates_trial_subscription()
    {
        var adminClient = CreateClient();
        var adminEmail = $"admin_{Guid.NewGuid():N}@example.com";
        await adminClient.RegisterAndLoginAsync(adminEmail);
        await _factory.EnsureSoleAdminRoleAsync(adminEmail);
        await adminClient.LoginAsync(adminEmail);

        var create = await adminClient.PostAsJsonAsync("/api/admin/subscription-plans",
            new CreateSubscriptionPlanRequest(
                $"Plan-{Guid.NewGuid():N}", "Trial plan", UserType.Individual, 9.99m, 99.99m, null, null, null, 10));
        create.EnsureSuccessStatusCode();
        var plan = await create.ReadJsonAsync<AdminSubscriptionPlanResponse>();

        var client = CreateClient();
        var email = $"tr_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        checkout.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();

        var confirm = await client.PostAsJsonAsync("/api/subscriptions/confirm",
            new ConfirmCheckoutRequest(session.SessionId));
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);

        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Status.Should().Be(Domain.Enums.SubscriptionStatus.Trial);
        current.TrialEndDate.Should().NotBeNull();
        (current.TrialEndDate!.Value - DateTime.UtcNow).TotalDays.Should().BeInRange(9, 11);
    }

    [Fact]
    public async Task Resubscribe_after_cancel_does_not_create_duplicate_subscription()
    {
        var client = CreateClient();
        var email = $"dup_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        async Task<(string SessionId, string StripeSubId)> CheckoutAndConfirmAsync()
        {
            var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
                new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
            checkout.StatusCode.Should().Be(HttpStatusCode.OK);
            var session = await checkout.ReadJsonAsync<CheckoutResponse>();

            var confirm = await client.PostAsJsonAsync("/api/subscriptions/confirm",
                new ConfirmCheckoutRequest(session.SessionId));
            confirm.StatusCode.Should().Be(HttpStatusCode.OK);

            var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
            stripeSubId.Should().NotBeNullOrEmpty();
            return (session.SessionId, stripeSubId!);
        }

        // First subscription: trial -> active (invoice paid) -> cancel-at-period-end
        await CheckoutAndConfirmAsync();
        (await _factory.CountUserSubscriptionsAsync(userId)).Should().Be(1);

        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        _factory.FakePayments.QueueInvoicePaid(stripeSubId!);
        using (var invoiceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"invoice-paid:{stripeSubId}"),
               })
        {
            invoiceRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(invoiceRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        (await _factory.CountUserSubscriptionsAsync(userId)).Should().Be(1);

        (await client.PostAsync("/api/subscriptions/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _factory.CountUserSubscriptionsAsync(userId)).Should().Be(1);

        // Cancel keeps access until period end: still Active, but checkout is blocked
        var canceled = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        canceled.Status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        canceled.CancelAtPeriodEnd.Should().BeTrue();

        var blockedResubscribe = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        blockedResubscribe.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Period ends -> Stripe deletes the subscription -> local row flips to Canceled
        _factory.FakePayments.QueueSubscriptionDeleted(stripeSubId!);
        using (var deletedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"subscription-deleted:{stripeSubId}"),
               })
        {
            deletedRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(deletedRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Resubscribe after period end: still exactly one row, now active again
        await CheckoutAndConfirmAsync();
        (await _factory.CountUserSubscriptionsAsync(userId)).Should().Be(1);

        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        current.TrialEndDate.Should().BeNull();
    }

    [Fact]
    public async Task Resubscribe_after_consumed_trial_gets_no_trial()
    {
        var client = CreateClient();
        var email = $"consumed_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Consume the trial by paying the first invoice (also nulls the fingerprint)
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        _factory.FakePayments.QueueInvoicePaid(stripeSubId!);
        using (var invoiceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"invoice-paid:{stripeSubId}"),
               })
        {
            invoiceRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(invoiceRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await client.PostAsync("/api/subscriptions/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Cancel keeps access until period end: still Active -> checkout blocked
        var blockedResubscribe = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        blockedResubscribe.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Period ends -> Stripe deletes the subscription -> local row flips to Canceled
        _factory.FakePayments.QueueSubscriptionDeleted(stripeSubId!);
        using (var deletedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"subscription-deleted:{stripeSubId}"),
               })
        {
            deletedRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(deletedRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var trialDaysBefore = _factory.FakePayments.RecordedTrialDays.Count;
        var resubscribe = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        resubscribe.StatusCode.Should().Be(HttpStatusCode.OK);

        // The consumed trial must not be offered again — no "1 day trial" in checkout
        _factory.FakePayments.RecordedTrialDays.Should().HaveCount(trialDaysBefore + 1);
        _factory.FakePayments.RecordedTrialDays.Last().Should().Be(0);

        var session2 = await resubscribe.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session2.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        current.TrialEndDate.Should().BeNull();
    }

    [Fact]
    public async Task Cancel_keeps_access_until_period_end()
    {
        var client = CreateClient();
        var email = $"keep_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Trial ends -> active (so the cancel path is the paid period-end branch)
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        _factory.FakePayments.QueueInvoicePaid(stripeSubId!);
        using (var invoiceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"invoice-paid:{stripeSubId}"),
               })
        {
            invoiceRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(invoiceRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await client.PostAsync("/api/subscriptions/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Access is kept: status stays Active, has-active stays true, flag is set
        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeTrue();

        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        current.CancelAtPeriodEnd.Should().BeTrue();
        current.EndDate.Should().NotBeNull();
    }

    [Fact]
    public async Task Reactivate_clears_cancel_without_new_checkout()
    {
        var client = CreateClient();
        var email = $"react_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Trial ends -> active (so the cancel path is the paid period-end branch)
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        _factory.FakePayments.QueueInvoicePaid(stripeSubId!);
        using (var invoiceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"invoice-paid:{stripeSubId}"),
               })
        {
            invoiceRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(invoiceRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await client.PostAsync("/api/subscriptions/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var checkoutCountBefore = _factory.FakePayments.RecordedTrialDays.Count;

        var reactivate = await client.PostAsync("/api/subscriptions/reactivate", null);
        reactivate.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // No new checkout session was created — reactivating never charges again
        _factory.FakePayments.RecordedTrialDays.Should().HaveCount(checkoutCountBefore);

        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        current.CancelAtPeriodEnd.Should().BeFalse();
        current.EndDate.Should().NotBeNull();
    }

    [Fact]
    public async Task Reactivate_when_not_scheduled_to_cancel_fails()
    {
        var client = CreateClient();
        var email = $"reactbad_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var reactivate = await client.PostAsync("/api/subscriptions/reactivate", null);
        reactivate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Reactivate_after_subscription_already_ended_returns_bad_request()
    {
        var client = CreateClient();
        var email = $"reactend_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Trial ends -> active, then cancel-at-period-end
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);
        _factory.FakePayments.QueueInvoicePaid(stripeSubId!);
        using (var invoiceRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"invoice-paid:{stripeSubId}"),
               })
        {
            invoiceRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(invoiceRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        (await client.PostAsync("/api/subscriptions/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Simulate the race: period already ended in Stripe, deleted webhook not yet processed
        _factory.FakePayments.ReactivateFailures.Add(stripeSubId!);

        var reactivate = await client.PostAsync("/api/subscriptions/reactivate", null);
        reactivate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Active_subscription_with_passed_end_date_is_not_has_active()
    {
        var client = CreateClient();
        var email = $"expired_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Simulate a missed customer.subscription.deleted webhook: row still Active but period ended
        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: true);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(-1));

        // The UI must not report an Active subscription whose paid period already ended.
        (await client.GetAsync("/api/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeFalse();

        // ...and the stale row must not block a new checkout (the old deadlock).
        var resubscribe = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        resubscribe.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Resubscribe_during_trial_resumes_remaining_days()
    {
        var client = CreateClient();
        var email = $"resume_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);

        // Cancel mid-trial: the trial keeps running (auto-renewal disabled), so the
        // subscription still counts as active and checkout stays blocked until it ends.
        (await client.PostAsync("/api/subscriptions/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var blocked = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Trial ends -> Stripe deletes the subscription -> local row flips to Canceled
        _factory.FakePayments.QueueSubscriptionDeleted(stripeSubId!);
        using (var deletedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"subscription-deleted:{stripeSubId}"),
               })
        {
            deletedRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(deletedRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Fingerprint still has a future TrialEndDate -> remaining days resume
        var trialDaysBefore = _factory.FakePayments.RecordedTrialDays.Count;
        var resubscribe = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        resubscribe.StatusCode.Should().Be(HttpStatusCode.OK);

        _factory.FakePayments.RecordedTrialDays.Should().HaveCount(trialDaysBefore + 1);
        _factory.FakePayments.RecordedTrialDays.Last().Should().BeGreaterThan(0);

        var session2 = await resubscribe.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session2.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var current = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        current.Status.Should().Be(Domain.Enums.SubscriptionStatus.Trial);
        current.TrialEndDate.Should().NotBeNull();
        (current.TrialEndDate!.Value - DateTime.UtcNow).TotalDays.Should().BeInRange(1, 8);
    }

    [Fact]
    public async Task Cancel_trial_keeps_access_and_disables_auto_renewal()
    {
        var client = CreateClient();
        var email = $"trialcancel_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var before = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        var stripeSubId = await _factory.GetSubscriptionStripeIdAsync(userId);

        // Cancel: trial keeps running, only auto-renewal is disabled
        (await client.PostAsync("/api/subscriptions/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeTrue();

        var after = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        after.Status.Should().Be(Domain.Enums.SubscriptionStatus.Trial);
        after.CancelAtPeriodEnd.Should().BeTrue();
        after.TrialEndDate.Should().Be(before.TrialEndDate);

        // Reactivate re-enables auto-renewal without a new checkout
        var checkoutCountBefore = _factory.FakePayments.RecordedTrialDays.Count;
        (await client.PostAsync("/api/subscriptions/reactivate", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.FakePayments.RecordedTrialDays.Should().HaveCount(checkoutCountBefore);

        var reactivated = await (await client.GetAsync("/api/subscriptions/current")).ReadJsonAsync<UserSubscriptionResponse>();
        reactivated.Status.Should().Be(Domain.Enums.SubscriptionStatus.Trial);
        reactivated.CancelAtPeriodEnd.Should().BeFalse();
        reactivated.TrialEndDate.Should().Be(before.TrialEndDate);

        // Trial ends -> Stripe deletes the subscription -> local row flips to Canceled
        _factory.FakePayments.QueueSubscriptionDeleted(stripeSubId!);
        using (var deletedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
               {
                   Content = new StringContent($"subscription-deleted:{stripeSubId}"),
               })
        {
            deletedRequest.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
            (await client.SendAsync(deletedRequest)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var hasActiveAfterEnd = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActiveAfterEnd.HasActiveSubscription.Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_marks_canceled_when_stripe_subscription_is_gone()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("recon_gone");

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(-2));

        await _factory.ReconcileSubscriptionsAsync();

        var (status, endDate, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Canceled);
        endDate.Should().NotBeNull();
        cancelAtPeriodEnd.Should().BeFalse();

        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_extends_period_when_stripe_subscription_is_still_active()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("recon_active");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(-2));

        var newPeriodEnd = DateTime.UtcNow.AddDays(21);
        _factory.FakePayments.Snapshots[stripeSubId] = new SubscriptionSnapshot("active", newPeriodEnd, null, false);

        var changed = await _factory.ReconcileSubscriptionsAsync();
        changed.Should().BeGreaterThan(0);

        var (status, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(newPeriodEnd, TimeSpan.FromSeconds(5));

        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeTrue();
    }

    [Fact]
    public async Task Reconcile_marks_expired_when_row_has_no_stripe_subscription_id()
    {
        var (_, userId, _) = await CreateIndividualSubscriptionAsync("recon_nostripe");

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(-2));
        await _factory.ClearUserSubscriptionStripeIdAsync(userId);

        await _factory.ReconcileSubscriptionsAsync();

        var (status, _, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Expired);
        cancelAtPeriodEnd.Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_repairs_null_end_date_from_stripe()
    {
        var (_, userId, _) = await CreateIndividualSubscriptionAsync("recon_nullend");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, null);

        var periodEnd = DateTime.UtcNow.AddDays(12);
        _factory.FakePayments.Snapshots[stripeSubId] = new SubscriptionSnapshot("active", periodEnd, null, false);

        await _factory.ReconcileSubscriptionsAsync();

        var (status, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(periodEnd, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Reconcile_uses_short_window_when_stripe_has_no_period_end()
    {
        var (_, userId, _) = await CreateIndividualSubscriptionAsync("recon_noperiod");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(-2));
        _factory.FakePayments.Snapshots[stripeSubId] =
            new SubscriptionSnapshot("active", null, null, false);

        await _factory.ReconcileSubscriptionsAsync();

        var (status, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(
            DateTime.UtcNow.Add(SubscriptionTiming.RenewalGrace), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Reconcile_consumes_trial_fingerprint_when_trial_converts_to_active()
    {
        var (_, userId, _) = await CreateIndividualSubscriptionAsync("recon_fingerprint");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        (await _factory.GetUserFingerprintTrialEndAsync(userId)).Should().NotBeNull();
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(-2));
        _factory.FakePayments.Snapshots[stripeSubId] =
            new SubscriptionSnapshot("active", DateTime.UtcNow.AddDays(30), null, false);

        await _factory.ReconcileSubscriptionsAsync();

        var (status, _, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        (await _factory.GetUserFingerprintTrialEndAsync(userId)).Should().BeNull();
    }

    [Fact]
    public async Task Reconcile_leaves_null_end_date_without_stripe_id_untouched()
    {
        var (_, userId, _) = await CreateIndividualSubscriptionAsync("recon_legacy");

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, null);
        await _factory.ClearUserSubscriptionStripeIdAsync(userId);

        await _factory.ReconcileSubscriptionsAsync();

        var (status, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().BeNull();
    }

    [Fact]
    public async Task Reconcile_marks_expired_company_row_without_stripe_subscription_id()
    {
        var (client, companyId) = await CreateCompanyAsync("recon_co");
        await _factory.SeedCompanySubscriptionAsync(companyId);
        await _factory.SetCompanySubscriptionEndDateAsync(companyId, DateTime.UtcNow.AddDays(-2));
        await _factory.ClearCompanySubscriptionStripeIdAsync(companyId);

        await _factory.ReconcileSubscriptionsAsync();

        var (status, _, cancelAtPeriodEnd) = await _factory.GetCompanySubscriptionDetailsAsync(companyId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Expired);
        cancelAtPeriodEnd.Should().BeFalse();
    }

    [Fact]
    public async Task Invoice_paid_without_subscription_id_is_ignored()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("nosubid");
        var before = await _factory.GetUserSubscriptionDetailsAsync(userId);

        _factory.FakePayments.QueueInvoicePaidWithoutSubscription();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent("invoice-paid-no-sub:cus_test"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await _factory.GetUserSubscriptionDetailsAsync(userId);
        after.Status.Should().Be(before.Status);
        after.EndDate.Should().Be(before.EndDate);
    }

    [Fact]
    public async Task Invoice_paid_never_moves_end_date_backwards()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("backwards");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        var futureEnd = DateTime.UtcNow.AddDays(20);
        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, futureEnd);

        // A late/duplicate invoice for an already finished period must not shorten the row.
        _factory.FakePayments.QueueInvoicePaid(stripeSubId, DateTime.UtcNow.AddDays(-3));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent($"invoice-paid:{stripeSubId}"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        var (_, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(futureEnd, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Subscription_updated_syncs_period_end_and_cancel_flag()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("upd_active");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        var periodEnd = DateTime.UtcNow.AddDays(40);
        _factory.FakePayments.QueueSubscriptionUpdated(
            stripeSubId, "active", currentPeriodEnd: periodEnd, cancelAtPeriodEnd: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent($"subscription-updated:{stripeSubId}"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        var (status, endDate, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(periodEnd, TimeSpan.FromSeconds(5));
        cancelAtPeriodEnd.Should().BeTrue();
    }

    [Fact]
    public async Task Subscription_updated_canceled_event_marks_row_canceled()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("upd_canceled");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        _factory.FakePayments.QueueSubscriptionUpdated(stripeSubId, "canceled");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent($"subscription-updated:{stripeSubId}"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        var (status, _, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Canceled);
        cancelAtPeriodEnd.Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_marks_row_canceled_when_stripe_subscription_is_missing()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("cancel_gone");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;
        _factory.FakePayments.MissingSubscriptions.Add(stripeSubId);

        var cancel = await client.PostAsync("/api/subscriptions/cancel", null);
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var (status, _, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Canceled);
        cancelAtPeriodEnd.Should().BeFalse();

        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_on_ended_period_stops_stripe_billing_immediately()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("cancel_ended");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(-1));
        _factory.FakePayments.Snapshots[stripeSubId] = new SubscriptionSnapshot("past_due", null, null, false);

        var cancel = await client.PostAsync("/api/subscriptions/cancel", null);
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);

        _factory.FakePayments.ImmediateCancels.Should().Contain(stripeSubId);

        var (status, _, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Canceled);
        cancelAtPeriodEnd.Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_after_local_period_end_keeps_paid_period_when_stripe_renewed()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("cancel_renewed");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddMinutes(-1));

        var paidUntil = DateTime.UtcNow.AddDays(30);
        _factory.FakePayments.Snapshots[stripeSubId] =
            new SubscriptionSnapshot("active", paidUntil, null, false);

        var cancel = await client.PostAsync("/api/subscriptions/cancel", null);
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);

        _factory.FakePayments.ImmediateCancels.Should().NotContain(stripeSubId);
        _factory.FakePayments.CancelAtPeriodEndRequests.Should().Contain(stripeSubId);

        var (status, endDate, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(paidUntil, TimeSpan.FromSeconds(5));
        cancelAtPeriodEnd.Should().BeTrue();
    }

    [Fact]
    public async Task Cancel_company_after_local_period_end_keeps_paid_period_when_stripe_renewed()
    {
        var (client, companyId) = await CreateCompanyAsync("cancelco_renewed");
        await _factory.SeedCompanySubscriptionAsync(companyId);
        var stripeSubId = (await _factory.GetCompanySubscriptionStripeIdAsync(companyId))!;

        await _factory.SetCompanySubscriptionStatusAsync(companyId, Domain.Enums.SubscriptionStatus.Active);
        await _factory.SetCompanySubscriptionEndDateAsync(companyId, DateTime.UtcNow.AddMinutes(-1));

        var paidUntil = DateTime.UtcNow.AddDays(30);
        _factory.FakePayments.Snapshots[stripeSubId] =
            new SubscriptionSnapshot("active", paidUntil, null, false);

        var cancel = await client.PostAsync($"/api/subscriptions/company/{companyId}/cancel", null);
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);

        _factory.FakePayments.ImmediateCancels.Should().NotContain(stripeSubId);
        _factory.FakePayments.CancelAtPeriodEndRequests.Should().Contain(stripeSubId);

        var (status, endDate, cancelAtPeriodEnd) = await _factory.GetCompanySubscriptionDetailsAsync(companyId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(paidUntil, TimeSpan.FromSeconds(5));
        cancelAtPeriodEnd.Should().BeTrue();
    }

    [Fact]
    public async Task Invoice_paid_uses_stripe_period_end_for_renewal()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("renewal");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(1));

        var periodEnd = DateTime.UtcNow.AddDays(30);
        _factory.FakePayments.QueueInvoicePaid(stripeSubId, periodEnd);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent($"invoice-paid:{stripeSubId}"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        var (_, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(periodEnd, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Stale_company_subscription_past_end_date_allows_new_checkout()
    {
        var (client, companyId) = await CreateCompanyAsync("staleco");
        await _factory.SeedCompanySubscriptionAsync(companyId);
        await _factory.SetCompanySubscriptionEndDateAsync(companyId, DateTime.UtcNow.AddDays(-1));

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=1")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Company);

        var checkout = await client.PostAsJsonAsync($"/api/subscriptions/company/{companyId}/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));

        checkout.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Checkout_webhook_without_metadata_is_ignored_without_creating_a_row()
    {
        var client = CreateClient();
        var email = $"nometa_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        _factory.FakePayments.QueueCheckoutWithoutMetadata();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent("checkout-no-metadata"),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _factory.CountUserSubscriptionsAsync(userId)).Should().Be(0);
    }

    [Fact]
    public async Task Free_trial_start_invoice_does_not_convert_trial()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("trial_invoice");

        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;
        var before = await _factory.GetUserSubscriptionTrialStateAsync(userId);
        before.Status.Should().Be(Domain.Enums.SubscriptionStatus.Trial);

        // Stripe creates a 0-amount invoice when the trial starts; it must not end the trial.
        _factory.FakePayments.QueueInvoicePaid(
            stripeSubId,
            currentPeriodEnd: DateTime.UtcNow.AddDays(7),
            amountPaid: 0,
            billingReason: "subscription_create");

        (await PostWebhookAsync(client, FakePaymentService.InvoicePaidBody(stripeSubId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await _factory.GetUserSubscriptionTrialStateAsync(userId);
        after.Status.Should().Be(Domain.Enums.SubscriptionStatus.Trial);
        after.TrialEndDate.Should().NotBeNull();
    }

    [Fact]
    public async Task Paid_invoice_converts_trial_to_active()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("paid_invoice");

        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;
        var periodEnd = DateTime.UtcNow.AddDays(30);

        _factory.FakePayments.QueueInvoicePaid(
            stripeSubId,
            currentPeriodEnd: periodEnd,
            amountPaid: 1500,
            billingReason: "subscription_cycle");

        (await PostWebhookAsync(client, FakePaymentService.InvoicePaidBody(stripeSubId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var (status, trialEndDate) = await _factory.GetUserSubscriptionTrialStateAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        trialEndDate.Should().BeNull();

        var (_, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(periodEnd, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Duplicate_stripe_event_is_processed_once()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("dup_event");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        var firstPeriodEnd = DateTime.UtcNow.AddDays(10);
        var secondPeriodEnd = DateTime.UtcNow.AddDays(40);
        const string eventId = "evt_duplicate_test";

        _factory.FakePayments.QueueEvent("dup-first", new PaymentWebhookEvent(
            "invoice.paid",
            new Dictionary<string, string>(),
            stripeSubId,
            "cus_test",
            CurrentPeriodEnd: firstPeriodEnd,
            StripeEventId: eventId,
            EventCreatedAt: DateTime.UtcNow,
            AmountPaid: 1000,
            BillingReason: "subscription_cycle"));

        (await PostWebhookAsync(client, "dup-first")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Same Stripe event id delivered under a different body: must be skipped.
        _factory.FakePayments.QueueEvent("dup-second", new PaymentWebhookEvent(
            "invoice.paid",
            new Dictionary<string, string>(),
            stripeSubId,
            "cus_test",
            CurrentPeriodEnd: secondPeriodEnd,
            StripeEventId: eventId,
            EventCreatedAt: DateTime.UtcNow.AddSeconds(1),
            AmountPaid: 1000,
            BillingReason: "subscription_cycle"));

        (await PostWebhookAsync(client, "dup-second")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (_, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(firstPeriodEnd, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Older_stripe_event_does_not_override_newer_state()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("event_order");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        var newerPeriodEnd = DateTime.UtcNow.AddDays(20);
        var now = DateTime.UtcNow;

        _factory.FakePayments.QueueEvent("order-newer", new PaymentWebhookEvent(
            "customer.subscription.updated",
            new Dictionary<string, string>(),
            stripeSubId,
            "cus_test",
            StripeStatus: "active",
            CurrentPeriodEnd: newerPeriodEnd,
            StripeEventId: "evt_order_newer",
            EventCreatedAt: now,
            CancelAtPeriodEnd: false));

        (await PostWebhookAsync(client, "order-newer")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Delivered afterwards but created earlier: must be ignored.
        _factory.FakePayments.QueueEvent("order-older", new PaymentWebhookEvent(
            "customer.subscription.updated",
            new Dictionary<string, string>(),
            stripeSubId,
            "cus_test",
            StripeStatus: "active",
            CurrentPeriodEnd: DateTime.UtcNow.AddDays(60),
            StripeEventId: "evt_order_older",
            EventCreatedAt: now.AddMinutes(-30),
            CancelAtPeriodEnd: true));

        (await PostWebhookAsync(client, "order-older")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (status, endDate, cancelAtPeriodEnd) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(newerPeriodEnd, TimeSpan.FromSeconds(5));
        cancelAtPeriodEnd.Should().BeFalse();
    }

    [Fact]
    public async Task Subscription_updated_revives_expired_row()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("revive");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        await _factory.SetUserSubscriptionStatusAsync(userId, Domain.Enums.SubscriptionStatus.Expired);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddDays(-1));

        var periodEnd = DateTime.UtcNow.AddDays(30);
        _factory.FakePayments.QueueEvent("revive-updated", new PaymentWebhookEvent(
            "customer.subscription.updated",
            new Dictionary<string, string>(),
            stripeSubId,
            "cus_test",
            StripeStatus: "active",
            CurrentPeriodEnd: periodEnd,
            StripeEventId: "evt_revive",
            EventCreatedAt: DateTime.UtcNow,
            CancelAtPeriodEnd: false));

        (await PostWebhookAsync(client, "revive-updated")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (status, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(periodEnd, TimeSpan.FromSeconds(5));

        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeTrue();
    }

    [Fact]
    public async Task Paused_subscription_event_revokes_access()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("paused");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        _factory.FakePayments.QueueEvent("paused-updated", new PaymentWebhookEvent(
            "customer.subscription.paused",
            new Dictionary<string, string>(),
            stripeSubId,
            "cus_test",
            StripeStatus: "paused",
            CurrentPeriodEnd: DateTime.UtcNow.AddDays(5),
            StripeEventId: "evt_paused",
            EventCreatedAt: DateTime.UtcNow));

        (await PostWebhookAsync(client, "paused-updated")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (status, _, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Expired);

        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_revives_recently_expired_row_when_stripe_is_active()
    {
        var (_, userId, _) = await CreateIndividualSubscriptionAsync("recon_revive");
        var stripeSubId = (await _factory.GetSubscriptionStripeIdAsync(userId))!;

        await _factory.SetUserSubscriptionStatusAsync(userId, Domain.Enums.SubscriptionStatus.Expired);
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddHours(-1));

        var periodEnd = DateTime.UtcNow.AddDays(20);
        _factory.FakePayments.Snapshots[stripeSubId] = new SubscriptionSnapshot("active", periodEnd, null, false);

        await _factory.ReconcileSubscriptionsAsync();

        var (status, endDate, _) = await _factory.GetUserSubscriptionDetailsAsync(userId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(periodEnd, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Active_subscription_inside_grace_window_still_has_access()
    {
        var (client, userId, _) = await CreateIndividualSubscriptionAsync("grace");

        await _factory.SetUserSubscriptionActiveAsync(userId, cancelAtPeriodEnd: false);

        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddMinutes(-5));
        (await client.GetAsync("/api/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.OK);
        var hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeTrue();

        // Outside the grace window access is gone.
        await _factory.SetUserSubscriptionEndDateAsync(userId, DateTime.UtcNow.AddMinutes(-30));
        (await client.GetAsync("/api/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        hasActive = await (await client.GetAsync("/api/subscriptions/has-active")).ReadJsonAsync<HasActiveSubscriptionResponse>();
        hasActive.HasActiveSubscription.Should().BeFalse();
    }

    [Fact]
    public async Task Company_subscription_updated_syncs_period_end()
    {
        var (client, companyId) = await CreateCompanyAsync("cosync");
        await _factory.SeedCompanySubscriptionAsync(companyId);
        var stripeSubId = (await _factory.GetCompanySubscriptionStripeIdAsync(companyId))!;

        var periodEnd = DateTime.UtcNow.AddDays(45);
        _factory.FakePayments.QueueEvent("cosync-updated", new PaymentWebhookEvent(
            "customer.subscription.updated",
            new Dictionary<string, string>(),
            stripeSubId,
            "cus_test",
            StripeStatus: "active",
            CurrentPeriodEnd: periodEnd,
            StripeEventId: "evt_cosync",
            EventCreatedAt: DateTime.UtcNow,
            CancelAtPeriodEnd: true));

        (await PostWebhookAsync(client, "cosync-updated")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (status, endDate, cancelAtPeriodEnd) = await _factory.GetCompanySubscriptionDetailsAsync(companyId);
        status.Should().Be(Domain.Enums.SubscriptionStatus.Active);
        endDate.Should().NotBeNull();
        endDate!.Value.Should().BeCloseTo(periodEnd, TimeSpan.FromSeconds(5));
        cancelAtPeriodEnd.Should().BeTrue();
    }

    private static async Task<HttpResponseMessage> PostWebhookAsync(HttpClient client, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/subscriptions/stripe-webhook")
        {
            Content = new StringContent(body),
        };
        request.Headers.TryAddWithoutValidation("Stripe-Signature", "valid-test-signature");
        return await client.SendAsync(request);
    }

    private async Task<(HttpClient Client, Guid UserId, Guid PlanId)> CreateIndividualSubscriptionAsync(string emailPrefix)
    {
        var client = CreateClient();
        var email = $"{emailPrefix}_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);
        var userId = await _factory.GetUserIdAsync(email);

        var plans = await (await client.GetAsync("/api/subscriptions/plans?userType=0")).ReadJsonAsync<List<SubscriptionPlanResponse>>();
        var plan = plans.First(p => p.UserType == UserType.Individual);

        var checkout = await client.PostAsJsonAsync("/api/subscriptions/create-checkout",
            new SubscribeRequest(plan.Id, BillingPeriod.Monthly, "http://localhost/ok", "http://localhost/cancel"));
        var session = await checkout.ReadJsonAsync<CheckoutResponse>();
        (await client.PostAsJsonAsync("/api/subscriptions/confirm", new ConfirmCheckoutRequest(session.SessionId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        return (client, userId, plan.Id);
    }

    private async Task<(HttpClient Client, Guid CompanyId)> CreateCompanyAsync(string namePrefix)
    {
        var client = CreateClient();
        var email = $"{namePrefix}_{Guid.NewGuid():N}@example.com";
        await client.RegisterAndLoginAsync(email);

        var companyResp = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest($"{namePrefix}-{Guid.NewGuid():N}"));
        companyResp.EnsureSuccessStatusCode();
        var company = await companyResp.ReadJsonAsync<CompanyResponse>();

        return (client, company.Id);
    }

    [Fact]
    public async Task Authorized_routes_require_auth()
    {
        var client = CreateClient();
        (await client.GetAsync("/api/subscriptions/has-active")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.PostAsync("/api/subscriptions/cancel", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
