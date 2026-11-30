using System.Linq.Expressions;
using Domain.Enums;
using Domain.Models;

namespace Application.Common;

/// <summary>
/// Shared "active subscription" predicate. Every access check, checkout guard and admin
/// operation must treat the paid period (status and EndDate) the same way so the rules cannot
/// drift apart.
/// </summary>
public static class SubscriptionQueries
{
    public static Expression<Func<UserSubscription, bool>> IsActiveUser(DateTime cutoff) =>
        s => (s.Status == SubscriptionStatus.Trial || s.Status == SubscriptionStatus.Active) &&
             (s.EndDate == null || s.EndDate > cutoff);

    public static Expression<Func<CompanySubscription, bool>> IsActiveCompany(DateTime cutoff) =>
        s => (s.Status == SubscriptionStatus.Trial || s.Status == SubscriptionStatus.Active) &&
             (s.EndDate == null || s.EndDate > cutoff);
}
