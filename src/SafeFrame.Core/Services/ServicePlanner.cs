using SafeFrame.Core.Changes;
using SafeFrame.Core.Recommendations;

namespace SafeFrame.Core.Services;

public sealed record ServicePlan(bool Allowed, string Reason, Recommendation? Recommendation);

/// <summary>
/// Turns "set service X to start type Y" into a previewable recommendation, after checking the
/// allowlist, permitted targets, dependencies and machine conditions. Also used by the broker.
/// </summary>
public static class ServicePlanner
{
    /// <param name="enforceConditions">
    /// False only in the broker: conditions (e.g. SSD + 16 GB) are about whether a suggestion is
    /// worthwhile, not about safety, and the user already saw them in the app's preview.
    /// </param>
    public static ServicePlan Plan(ServiceInfo service, ServiceStartType target, IReadOnlyCollection<ServiceInfo> allServices,
        ServiceContext? context, bool enforceConditions = true)
    {
        var c = ServiceCatalog.Classify(service);
        if (!c.IsChangeable)
            return Blocked(c.Risk == ServiceRisk.Locked ? "This service is locked: " + c.Recommendation : "SafeFrame doesn't change services it doesn't know.");
        if (!c.AllowedTargets.Contains(target))
            return Blocked($"{ServiceText.Pretty(target)} isn't allowed for this service.");
        if (service.StartType == target)
            return Blocked($"It's already set to {ServiceText.Pretty(target)}.");
        if (service.StartType is ServiceStartType.Unknown)
            return Blocked("The current start type couldn't be read.");

        if (target is ServiceStartType.Manual or ServiceStartType.Disabled)
        {
            var byName = allServices.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var depName in service.Dependents)
            {
                if (!byName.TryGetValue(depName, out var dep)) continue;
                if (dep.State == ServiceRunState.Running || dep.StartType is ServiceStartType.Automatic or ServiceStartType.AutomaticDelayed)
                    return Blocked($"\"{(string.IsNullOrEmpty(dep.DisplayName) ? dep.Name : dep.DisplayName)}\" depends on this service, so it can't be set to {ServiceText.Pretty(target)}.");
            }
        }

        if (enforceConditions && c.Condition == ServiceCondition.SsdAndAtLeast16GB && target is ServiceStartType.Manual or ServiceStartType.Disabled)
        {
            if (context is null || !context.SystemDriveIsSsd || context.RamGiB < 15.5)
                return Blocked("Only offered when Windows is on an SSD and the PC has at least 16 GB of memory; otherwise this service helps more than it costs.");
        }

        var risk = c.Risk == ServiceRisk.Medium || target == ServiceStartType.Disabled || service.HasTriggers
            ? RiskLevel.Medium : RiskLevel.Low;
        var display = string.IsNullOrEmpty(service.DisplayName) ? service.Name : service.DisplayName;
        var triggerNote = service.HasTriggers
            ? " This service can also be started on demand by Windows triggers; with Disabled those triggers can't start it."
            : "";

        var rec = new Recommendation
        {
            Id = "service:" + service.Name,
            Title = $"Set \"{display}\" to {ServiceText.Pretty(target)}",
            Category = RecommendationCategory.Environment,
            EstimatedImpact = ImpactLevel.Low,
            Risk = risk,
            Explanation = c.Purpose + " " + (c.SuggestedTarget == target ? "This matches SafeFrame's suggestion." : "You chose this setting.") +
                          " The change takes effect after the next restart (a running service is not stopped).",
            AffectedAreas = c.Impact + triggerNote,
            ReversalMethod = $"Undo in History restores {ServiceText.Pretty(service.StartType)}. Requires administrator approval, like the change itself.",
            TechnicalDetail = $"ChangeServiceConfig({service.Name}, {target}) via SafeFrame's elevated helper. A restore point is requested first.",
            ProposedChanges = new[]
            {
                new ProposedChange
                {
                    Kind = ChangeKinds.ServiceStartType, Target = service.Name, DisplayName = display + " start type",
                    CurrentValue = service.StartType.ToString(), CurrentDisplay = ServiceText.Pretty(service.StartType),
                    NewValue = target.ToString(), NewDisplay = ServiceText.Pretty(target),
                },
            },
        };
        return new ServicePlan(true, risk == RiskLevel.Medium ? "Medium risk — needs extra confirmation." : "Low risk.", rec);
    }

    private static ServicePlan Blocked(string reason) => new(false, reason, null);
}
