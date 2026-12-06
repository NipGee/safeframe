using SafeFrame.Core.Changes;
using SafeFrame.Core.Privileged;
using SafeFrame.Core.Services;

namespace SafeFrame.Windows.Services;

/// <summary>
/// Client side of a service start-type change: reads locally (no admin), writes through the
/// elevated broker, which repeats every check against live state before writing.
/// </summary>
public sealed class ServiceStartTypeHandler : IChangeHandler, IRestorePointWorthyHandler
{
    private readonly IServiceInventory _inventory;
    private readonly Func<IPrivilegedBroker> _broker;

    public ServiceStartTypeHandler(IServiceInventory inventory, Func<IPrivilegedBroker> broker)
    {
        _inventory = inventory;
        _broker = broker;
    }

    public string Kind => ChangeKinds.ServiceStartType;

    public string ReadCurrent(string target) =>
        (_inventory.Read(target) ?? throw new InvalidOperationException($"Service {target} was not found.")).StartType.ToString();

    public string Describe(string target, string value) =>
        Enum.TryParse<ServiceStartType>(value, out var t) ? ServiceText.Pretty(t) : value;

    public bool IsAllowed(string target, string value, out string reason)
    {
        if (!Enum.TryParse<ServiceStartType>(value, out var t) || !Enum.IsDefined(t)) { reason = "Unknown start type."; return false; }
        var info = _inventory.Read(target);
        if (info is null) { reason = "Service not found."; return false; }
        var c = ServiceCatalog.Classify(info);
        if (!c.AllowedTargets.Contains(t)) { reason = $"{ServiceText.Pretty(t)} isn't allowed for this service."; return false; }
        reason = "ok";
        return true;
    }

    public void Apply(string target, string value)
    {
        if (!IsAllowed(target, value, out var why)) throw new InvalidOperationException(why);
        _broker().SetServiceStartType(target, Enum.Parse<ServiceStartType>(value));
    }
}
