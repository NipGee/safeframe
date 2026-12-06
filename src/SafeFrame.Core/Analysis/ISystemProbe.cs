namespace SafeFrame.Core.Analysis;

/// <summary>Read-only system inspection. Implementations must never change system state.</summary>
public interface ISystemProbe
{
    Task<SystemSnapshot> CaptureAsync(CancellationToken cancellationToken = default);
}
