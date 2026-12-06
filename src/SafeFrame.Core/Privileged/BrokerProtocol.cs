using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SafeFrame.Core.Services;
using SafeFrame.Core.Startup;

namespace SafeFrame.Core.Privileged;

/// <summary>
/// The complete set of things the elevated helper will do. There is no generic "run" or "write
/// registry" operation: anything not listed here cannot be requested.
/// </summary>
public enum BrokerOp { SetServiceStartType, SetStartupApproval, CreateRestorePoint, Goodbye }

public sealed record BrokerRequest
{
    public int Id { get; init; }
    public BrokerOp Op { get; init; }
    public string? Service { get; init; }
    public ServiceStartType? StartType { get; init; }
    public StartupLocation? Location { get; init; }
    public string? EntryName { get; init; }
    public string? ApprovalRaw { get; init; }
    public string? Description { get; init; }
}

public sealed record BrokerResponse
{
    public int Id { get; init; }
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public RestorePointOutcome? RestorePoint { get; init; }
    public string? Message { get; init; }
}

/// <summary>Length-prefixed JSON messages with a hard size cap and strict schema.</summary>
public static class BrokerProtocol
{
    public const int MaxMessageBytes = 4096;

    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Write<T>(Stream stream, T message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, Options);
        if (body.Length > MaxMessageBytes) throw new InvalidDataException("Message too large.");
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, body.Length);
        stream.Write(len);
        stream.Write(body);
        stream.Flush();
    }

    /// <summary>Returns null on clean end-of-stream. Throws <see cref="InvalidDataException"/> on anything malformed.</summary>
    public static T? Read<T>(Stream stream) where T : class
    {
        var len = new byte[4];
        if (!ReadExactly(stream, len, allowEof: true)) return null;
        var size = BinaryPrimitives.ReadInt32LittleEndian(len);
        if (size <= 0 || size > MaxMessageBytes) throw new InvalidDataException("Invalid message length.");
        var body = new byte[size];
        if (!ReadExactly(stream, body, allowEof: false)) throw new InvalidDataException("Truncated message.");
        try { return JsonSerializer.Deserialize<T>(body, Options) ?? throw new InvalidDataException("Empty message."); }
        catch (JsonException ex) { throw new InvalidDataException("Malformed message: " + ex.Message); }
    }

    private static bool ReadExactly(Stream s, byte[] buf, bool allowEof)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = s.Read(buf, read, buf.Length - read);
            if (n == 0)
            {
                if (read == 0 && allowEof) return false;
                throw new InvalidDataException("Unexpected end of stream.");
            }
            read += n;
        }
        return true;
    }
}

/// <summary>
/// Shape validation the broker applies to every request before doing anything. Semantic checks
/// (allowlist, dependencies, item exists) happen afterwards against live system state.
/// </summary>
public static class BrokerPolicy
{
    private static readonly Regex ServiceName = new("^[A-Za-z0-9_.-]{1,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex DescriptionText = new("^[A-Za-z0-9 :._()\\-\"']{1,120}$", RegexOptions.CultureInvariant);

    public static bool TryValidate(BrokerRequest r, out string error)
    {
        error = "";
        switch (r.Op)
        {
            case BrokerOp.SetServiceStartType:
                if (r.Service is null || !ServiceName.IsMatch(r.Service)) { error = "Invalid service name."; return false; }
                if (r.StartType is not (ServiceStartType.Automatic or ServiceStartType.AutomaticDelayed or ServiceStartType.Manual or ServiceStartType.Disabled))
                { error = "Start type not allowed."; return false; }
                if (!ServiceCatalog.AllowlistedNames.Contains(r.Service, StringComparer.OrdinalIgnoreCase))
                { error = "Service is not on SafeFrame's allowlist."; return false; }
                return NoExtra(r, nameof(r.Service), nameof(r.StartType), out error);

            case BrokerOp.SetStartupApproval:
                if (r.Location is not (StartupLocation.LocalMachineRun or StartupLocation.LocalMachineRun32 or StartupLocation.CommonStartupFolder))
                { error = "Only all-users startup entries are handled by the helper."; return false; }
                if (r.EntryName is null || !StartupApproval.IsValidName(r.EntryName)) { error = "Invalid startup entry name."; return false; }
                if (r.ApprovalRaw is null || !StartupApproval.IsValidRaw(r.ApprovalRaw)) { error = "Invalid startup approval value."; return false; }
                return NoExtra(r, nameof(r.Location), nameof(r.EntryName), out error, nameof(r.ApprovalRaw));

            case BrokerOp.CreateRestorePoint:
                if (r.Description is null || !DescriptionText.IsMatch(r.Description)) { error = "Invalid description."; return false; }
                return NoExtra(r, nameof(r.Description), null, out error);

            case BrokerOp.Goodbye:
                return NoExtra(r, null, null, out error);

            default:
                error = "Unknown operation.";
                return false;
        }
    }

    /// <summary>Rejects requests that carry fields unrelated to their operation.</summary>
    private static bool NoExtra(BrokerRequest r, string? a, string? b, out string error, string? c = null)
    {
        var allowed = new HashSet<string?> { a, b, c };
        var present = new List<string>();
        if (r.Service is not null) present.Add(nameof(r.Service));
        if (r.StartType is not null) present.Add(nameof(r.StartType));
        if (r.Location is not null) present.Add(nameof(r.Location));
        if (r.EntryName is not null) present.Add(nameof(r.EntryName));
        if (r.ApprovalRaw is not null) present.Add(nameof(r.ApprovalRaw));
        if (r.Description is not null) present.Add(nameof(r.Description));
        var extra = present.FirstOrDefault(p => !allowed.Contains(p));
        error = extra is null ? "" : $"Unexpected field {extra}.";
        return extra is null;
    }
}

/// <summary>Client-side view of the helper. Implementations launch it with a UAC prompt on first use.</summary>
public interface IPrivilegedBroker : IDisposable
{
    void SetServiceStartType(string service, ServiceStartType startType);
    void SetStartupApproval(StartupLocation location, string entryName, string approvalRaw);
    RestorePointResult CreateRestorePoint(string description);
}

/// <summary>Raised when the user declines the administrator prompt.</summary>
public sealed class ElevationDeclinedException() : Exception("Administrator approval was declined.");
