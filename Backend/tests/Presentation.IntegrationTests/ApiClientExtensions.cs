using System.Net.Http.Json;
using System.Text.Json;
using Application.Caching;
using Application.DTos.Request;
using Application.Interfaces;
using Domain.Enums;
using Domain.Models;
using FluentAssertions;
using Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Presentation.IntegrationTests;

public static class ApiClientExtensions
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public const string DefaultPassword = "TestPass123!!";

    public static async Task<HttpResponseMessage> RegisterAsync(
        this HttpClient client,
        string email,
        string password = DefaultPassword,
        string firstName = "Test",
        string lastName = "User",
        UserType userType = UserType.Individual,
        string? inviteToken = null)
    {
        return await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            email, password, firstName, lastName, userType, inviteToken));
    }

    public static async Task<HttpResponseMessage> LoginAsync(
        this HttpClient client,
        string email,
        string password = DefaultPassword)
    {
        return await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password));
    }

    public static async Task RegisterAndLoginAsync(
        this HttpClient client,
        string email,
        string password = DefaultPassword)
    {
        var register = await client.RegisterAsync(email, password);
        register.EnsureSuccessStatusCode();
    }

    public static async Task SeedActiveSubscriptionAsync(this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();

        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found for subscription seed.");

        var plan = db.SubscriptionPlans.First(p => p.UserType == UserType.Individual && p.IsActive);

        await SeedSubscriptionForPlanAsync(factory, user.Id, plan.Id, "sub_seed");
    }

    public static async Task SeedSubscriptionForPlanAsync(
        this ApiFactory factory, Guid userId, Guid planId, string subPrefix = "sub_seed")
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var plan = db.SubscriptionPlans.First(p => p.Id == planId);

        db.UserSubscriptions.Add(new UserSubscription
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            PlanId = planId,
            Price = plan.MonthlyPrice,
            BillingPeriod = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow,
            EndDate = DateTime.UtcNow.AddDays(7),
            Status = SubscriptionStatus.Trial,
            StripeSubscriptionId = $"{subPrefix}_{Guid.NewGuid():N}",
            TrialEndDate = DateTime.UtcNow.AddDays(7),
        });

        await db.SaveChangesAsync();
    }

    public static async Task SeedCompanySubscriptionAsync(this ApiFactory factory, Guid companyId, int? maxUsers = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var plan = db.SubscriptionPlans.First(p => p.UserType == UserType.Company && p.IsActive);

        db.CompanySubscriptions.Add(new CompanySubscription
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            PlanId = plan.Id,
            Price = plan.MonthlyPrice,
            BillingPeriod = BillingPeriod.Monthly,
            MaxUsers = maxUsers ?? plan.MaxUsers,
            StartDate = DateTime.UtcNow,
            EndDate = DateTime.UtcNow.AddDays(7),
            Status = SubscriptionStatus.Trial,
            StripeSubscriptionId = $"sub_seed_co_{Guid.NewGuid():N}",
            TrialEndDate = DateTime.UtcNow.AddDays(7),
        });

        await db.SaveChangesAsync();
    }

    public static async Task SetCompanyNameAsync(this ApiFactory factory, Guid companyId, string name)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var company = await db.Companies.FirstAsync(c => c.Id == companyId);
        company.Name = name;
        await db.SaveChangesAsync();
    }

    public static async Task<Guid> GetUserIdAsync(this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");
        return user.Id;
    }

    public static async Task<CachedChartResult?> GetCachedChartResultAsync(
        this ApiFactory factory,
        Guid userId,
        Guid chartId)
    {
        using var scope = factory.Services.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<IChartResultCache>();
        return await cache.GetAsync(userId, chartId);
    }

    public static async Task<Guid> SeedIndividualPlanWithDashboardLimitAsync(this ApiFactory factory, int maxDashboards)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(),
            Name = $"DashboardLimited-{Guid.NewGuid():N}",
            UserType = UserType.Individual,
            MonthlyPrice = 9.99m,
            YearlyPrice = 99.99m,
            MaxDashboards = maxDashboards,
            IsActive = true,
        };

        db.SubscriptionPlans.Add(plan);
        await db.SaveChangesAsync();
        return plan.Id;
    }

    public static async Task<Guid> SeedSavedChartAsync(this ApiFactory factory, Guid userId, string title)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var chart = new SavedChart
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Title = title,
            ChartType = "bar",
            XAxis = "category",
            YAxis = ["amount"],
            Aggregation = "sum",
            SqlQuery = "SELECT category, SUM(amount) AS amount FROM sales GROUP BY category",
        };

        db.SavedCharts.Add(chart);
        await db.SaveChangesAsync();
        return chart.Id;
    }

    public static async Task<Guid> SeedSavedChartWithConnectionAsync(
        this ApiFactory factory, Guid userId, string title, Guid connectionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var chart = new SavedChart
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Title = title,
            ChartType = "bar",
            XAxis = "category",
            YAxis = ["amount"],
            Aggregation = "sum",
            SqlQuery = "SELECT category, SUM(amount) AS amount FROM sales GROUP BY category",
            ConnectionId = connectionId,
            TableName = "sales",
        };

        db.SavedCharts.Add(chart);
        await db.SaveChangesAsync();
        return chart.Id;
    }

    public static async Task<Guid> SeedCompanyConnectionAsync(
        this ApiFactory factory, Guid userId, Guid companyId, string name, ConnectionVisibility visibility)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var connection = new ExternalConnection
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CompanyId = companyId,
            Name = name,
            DbProvider = DbProvider.PostgreSql,
            EncryptedConnectionString = "test",
            IsVerified = true,
            Visibility = visibility,
        };

        db.ExternalConnections.Add(connection);
        await db.SaveChangesAsync();
        return connection.Id;
    }

    public static async Task<(Guid? CompanyId, ConnectionVisibility Visibility, List<Guid> AllowedRoleIds)> GetConnectionAccessAsync(
        this ApiFactory factory, Guid connectionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connection = await db.ExternalConnections
            .AsNoTracking()
            .FirstAsync(c => c.Id == connectionId);
        return (connection.CompanyId, connection.Visibility, connection.AllowedRoleIds);
    }

    public static async Task<Guid?> GetUserCompanyRoleIdAsync(this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");
        return user.CompanyRoleId;
    }

    public static async Task<int> GetAccessFailedCountAsync(this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");
        return await users.GetAccessFailedCountAsync(user);
    }

    public static async Task<int> GetTwoFactorFailedAttemptsAsync(this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");
        var stored = await users.GetAuthenticationTokenAsync(user, "AI-Dashboard", "TwoFactorFailedAttempts");
        return int.TryParse(stored, out var value) ? value : 0;
    }

    public static async Task SetUserLockoutAsync(this ApiFactory factory, string email, DateTimeOffset lockoutEnd)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");
        await users.SetLockoutEndDateAsync(user, lockoutEnd);
    }

    public static async Task<(bool IsDeactivated, DateTime? DeletionScheduledAt)> GetUserDeletionStateAsync(
        this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");
        return (user.DeletionScheduledAt is not null, user.DeletionScheduledAt);
    }

    public static async Task SetUserDeletionScheduledAtAsync(this ApiFactory factory, string email, DateTime scheduledAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.FirstAsync(u => u.Email == email);
        user.DeletionScheduledAt = scheduledAt;
        await db.SaveChangesAsync();
    }

    public static async Task<Guid?> GetDashboardOwnerAsync(this ApiFactory factory, Guid dashboardId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Dashboards
            .Where(d => d.Id == dashboardId)
            .Select(d => d.UserId)
            .FirstOrDefaultAsync();
    }

    public static async Task<Guid> GetSavedChartOwnerAsync(this ApiFactory factory, Guid chartId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.SavedCharts
            .Where(c => c.Id == chartId)
            .Select(c => c.UserId)
            .FirstAsync();
    }

    public static async Task VerifySubscriptionStillActiveAsync(this ApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions
            .FirstOrDefaultAsync(s => s.UserId == userId);
        subscription.Should().NotBeNull();
        subscription!.Status.Should().Be(SubscriptionStatus.Trial);
    }

    public static async Task VerifySubscriptionOnPlanAsync(this ApiFactory factory, Guid userId, Guid planId, decimal price)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions
            .FirstOrDefaultAsync(s => s.UserId == userId);
        subscription.Should().NotBeNull();
        subscription!.PlanId.Should().Be(planId);
        subscription.Price.Should().Be(price);
    }

    public static async Task<string?> GetSubscriptionStripeIdAsync(this ApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.UserSubscriptions
            .Where(s => s.UserId == userId)
            .Select(s => s.StripeSubscriptionId)
            .FirstOrDefaultAsync();
    }

    public static async Task SetNextPriceAsync(this ApiFactory factory, Guid userId, decimal nextPrice)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions.FirstAsync(s => s.UserId == userId);
        subscription.NextPrice = nextPrice;
        subscription.NextPriceEffectiveDate = DateTime.UtcNow.AddDays(10);
        await db.SaveChangesAsync();
    }

    public static async Task<int> CountUserSubscriptionsAsync(this ApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.UserSubscriptions.CountAsync(s => s.UserId == userId);
    }

    public static async Task<(Domain.Enums.SubscriptionStatus Status, bool CancelAtPeriodEnd)> GetUserSubscriptionStateAsync(this ApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions.FirstAsync(s => s.UserId == userId);
        return (subscription.Status, subscription.CancelAtPeriodEnd);
    }

    public static async Task SetUserSubscriptionEndDateAsync(this ApiFactory factory, Guid userId, DateTime? endDate)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions.FirstAsync(s => s.UserId == userId);
        subscription.EndDate = endDate;
        await db.SaveChangesAsync();
    }

    public static async Task ClearUserSubscriptionStripeIdAsync(this ApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions.FirstAsync(s => s.UserId == userId);
        subscription.StripeSubscriptionId = null;
        await db.SaveChangesAsync();
    }

    public static async Task SetUserSubscriptionStatusAsync(
        this ApiFactory factory, Guid userId, Domain.Enums.SubscriptionStatus status)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions.FirstAsync(s => s.UserId == userId);
        subscription.Status = status;
        await db.SaveChangesAsync();
    }

    public static async Task<(Domain.Enums.SubscriptionStatus Status, DateTime? TrialEndDate)> GetUserSubscriptionTrialStateAsync(
        this ApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions.FirstAsync(s => s.UserId == userId);
        return (subscription.Status, subscription.TrialEndDate);
    }

    public static async Task<DateTime?> GetUserFingerprintTrialEndAsync(
        this ApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.CardFingerprints
            .Where(f => f.UserId == userId)
            .Select(f => f.TrialEndDate)
            .FirstOrDefaultAsync();
    }

    public static async Task<(Domain.Enums.SubscriptionStatus Status, DateTime? EndDate, bool CancelAtPeriodEnd)> GetUserSubscriptionDetailsAsync(
        this ApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions.FirstAsync(s => s.UserId == userId);
        return (subscription.Status, subscription.EndDate, subscription.CancelAtPeriodEnd);
    }

    public static async Task SetCompanySubscriptionEndDateAsync(this ApiFactory factory, Guid companyId, DateTime endDate)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.CompanySubscriptions.FirstAsync(s => s.CompanyId == companyId);
        subscription.EndDate = endDate;
        await db.SaveChangesAsync();
    }

    public static async Task SetCompanySubscriptionStatusAsync(
        this ApiFactory factory, Guid companyId, Domain.Enums.SubscriptionStatus status)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.CompanySubscriptions.FirstAsync(s => s.CompanyId == companyId);
        subscription.Status = status;
        await db.SaveChangesAsync();
    }

    public static async Task<(Domain.Enums.SubscriptionStatus Status, DateTime? EndDate, bool CancelAtPeriodEnd)> GetCompanySubscriptionDetailsAsync(
        this ApiFactory factory, Guid companyId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.CompanySubscriptions.FirstAsync(s => s.CompanyId == companyId);
        return (subscription.Status, subscription.EndDate, subscription.CancelAtPeriodEnd);
    }

    public static async Task ClearCompanySubscriptionStripeIdAsync(this ApiFactory factory, Guid companyId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.CompanySubscriptions.FirstAsync(s => s.CompanyId == companyId);
        subscription.StripeSubscriptionId = null;
        await db.SaveChangesAsync();
    }

    public static async Task<string?> GetCompanySubscriptionStripeIdAsync(this ApiFactory factory, Guid companyId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.CompanySubscriptions
            .Where(s => s.CompanyId == companyId)
            .Select(s => s.StripeSubscriptionId)
            .FirstOrDefaultAsync();
    }

    public static async Task<int> ReconcileSubscriptionsAsync(this ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var subscriptionService = scope.ServiceProvider.GetRequiredService<ISubscriptionService>();
        return await subscriptionService.ReconcileSubscriptionsAsync();
    }

    public static async Task SetUserSubscriptionActiveAsync(this ApiFactory factory, Guid userId, bool cancelAtPeriodEnd)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var subscription = await db.UserSubscriptions.FirstAsync(s => s.UserId == userId);
        subscription.Status = Domain.Enums.SubscriptionStatus.Active;
        subscription.CancelAtPeriodEnd = cancelAtPeriodEnd;
        subscription.TrialEndDate = null;
        await db.SaveChangesAsync();
    }

    public static async Task EnsureAdminRoleAsync(this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");
        if (!await users.IsInRoleAsync(user, "Admin"))
            await users.AddToRoleAsync(user, "Admin");
    }

    public static async Task EnsureSoleAdminRoleAsync(this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");

        var admins = await users.GetUsersInRoleAsync("Admin");
        foreach (var admin in admins.Where(a => a.Id != user.Id))
            await users.RemoveFromRoleAsync(admin, "Admin");

        if (!await users.IsInRoleAsync(user, "Admin"))
            await users.AddToRoleAsync(user, "Admin");
    }

    public static async Task EnsureModeratorRoleAsync(this ApiFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByEmailAsync(email)
            ?? throw new InvalidOperationException($"User {email} not found.");
        if (!await users.IsInRoleAsync(user, "Moderator"))
            await users.AddToRoleAsync(user, "Moderator");
    }

    public static async Task<T> ReadJsonAsync<T>(this HttpResponseMessage response)
    {
        var payload = await response.Content.ReadFromJsonAsync<T>(JsonOptions);
        return payload ?? throw new InvalidOperationException("Response body was empty.");
    }
}
