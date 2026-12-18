using AndroidVidStream.Desktop.Protocol;
using Makaretu.Dns;

namespace AndroidVidStream.Desktop.Networking;

public sealed class MdnsBroadcaster : IDisposable
{
    public const string ServiceName = "_androidvidstream._tcp";

    private readonly string _hostName;
    private readonly string _fingerprintPrefix;
    private readonly int _port;
    private readonly object _sync = new();

    private ServiceDiscovery? _serviceDiscovery;
    private ServiceProfile? _profile;
    private bool _disposed;

    public bool IsAdvertising
    {
        get
        {
            lock (_sync)
            {
                return _serviceDiscovery is not null;
            }
        }
    }

    public MdnsBroadcaster(
        string fingerprintPrefix,
        string? hostName = null,
        int port = ProtocolConstants.WirelessPort)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprintPrefix);
        if (fingerprintPrefix.Length < 16)
        {
            throw new ArgumentException("Fingerprint prefix must be at least 16 hex characters.", nameof(fingerprintPrefix));
        }

        _fingerprintPrefix = fingerprintPrefix[..16].ToLowerInvariant();
        _hostName = string.IsNullOrWhiteSpace(hostName) ? Environment.MachineName : hostName;
        _port = port;
    }

    public static IReadOnlyDictionary<string, string> BuildTxtRecords(string hostName, string fingerprintPrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprintPrefix);

        var fp = fingerprintPrefix.Length >= 16
            ? fingerprintPrefix[..16].ToLowerInvariant()
            : throw new ArgumentException("Fingerprint prefix must be at least 16 hex characters.", nameof(fingerprintPrefix));

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = hostName,
            ["ver"] = ProtocolConstants.Version.ToString(),
            ["fp"] = fp,
        };
    }

    public static ServiceProfile CreateServiceProfile(string hostName, string fingerprintPrefix, int port = ProtocolConstants.WirelessPort)
    {
        var profile = new ServiceProfile(hostName, ServiceName, checked((ushort)port));
        foreach (var (key, value) in BuildTxtRecords(hostName, fingerprintPrefix))
        {
            profile.AddProperty(key, value);
        }

        return profile;
    }

    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_serviceDiscovery is not null)
            {
                return;
            }

            _profile = CreateServiceProfile(_hostName, _fingerprintPrefix, _port);
            _serviceDiscovery = new ServiceDiscovery();
            _serviceDiscovery.Advertise(_profile);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (_serviceDiscovery is null)
            {
                return;
            }

            try
            {
                if (_profile is not null)
                {
                    _serviceDiscovery.Unadvertise(_profile);
                }
            }
            finally
            {
                _serviceDiscovery.Dispose();
                _serviceDiscovery = null;
                _profile = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }
}
