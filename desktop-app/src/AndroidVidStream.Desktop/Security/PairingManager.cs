using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AndroidVidStream.Desktop.Protocol;

namespace AndroidVidStream.Desktop.Security;

public sealed record TrustedDeviceRecord(
    string DeviceName,
    string AuthToken,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset LastSeenUtc);

public sealed class PairingManager
{
    public static readonly TimeSpan DefaultPinLifetime = TimeSpan.FromMinutes(5);

    private readonly object _sync = new();
    private readonly string _serverCertFingerprintHex;
    private readonly string? _tokenStorePath;
    private readonly TimeProvider _timeProvider;
    private readonly List<TrustedDeviceRecord> _trustedDevices = [];

    private string? _activePin;
    private DateTimeOffset _pinExpiresAt;

    public PairingManager(
        string serverCertFingerprintHex,
        string? tokenStorePath = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverCertFingerprintHex);
        _serverCertFingerprintHex = serverCertFingerprintHex.ToLowerInvariant();
        _tokenStorePath = tokenStorePath;
        _timeProvider = timeProvider ?? TimeProvider.System;

        LoadPersistedDevices();
    }

    public string ServerCertFingerprintHex => _serverCertFingerprintHex;

    public bool HasTrustedDevices
    {
        get
        {
            lock (_sync)
            {
                return _trustedDevices.Count > 0;
            }
        }
    }

    public IReadOnlyList<TrustedDeviceRecord> GetTrustedDevices()
    {
        lock (_sync)
        {
            return _trustedDevices.ToList();
        }
    }

    public string? ActivePin
    {
        get
        {
            lock (_sync)
            {
                return _activePin is not null && _timeProvider.GetUtcNow() <= _pinExpiresAt
                    ? _activePin
                    : null;
            }
        }
    }

    public string GeneratePin()
    {
        var pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        lock (_sync)
        {
            _activePin = pin;
            _pinExpiresAt = _timeProvider.GetUtcNow() + DefaultPinLifetime;
        }

        return pin;
    }

    public static string ComputePairingHmacHex(string pin, string clientNonce, string serverCertFingerprintHex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientNonce);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverCertFingerprintHex);

        var keyBytes = Encoding.UTF8.GetBytes(pin);
        var msgBytes = Encoding.UTF8.GetBytes(clientNonce + serverCertFingerprintHex.ToLowerInvariant());
        var mac = HMACSHA256.HashData(keyBytes, msgBytes);
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    public bool TryPair(PairRequestMessage request, out string? authToken, out string? errorReason)
    {
        ArgumentNullException.ThrowIfNull(request);
        authToken = null;
        errorReason = null;

        lock (_sync)
        {
            if (_activePin is null || _timeProvider.GetUtcNow() > _pinExpiresAt)
            {
                _activePin = null;
                errorReason = "PIN_EXPIRED";
                return false;
            }

            if (string.IsNullOrWhiteSpace(request.ClientNonce) || string.IsNullOrWhiteSpace(request.Hmac))
            {
                errorReason = "INVALID_PIN";
                return false;
            }

            byte[] providedMac;
            try
            {
                providedMac = Convert.FromHexString(request.Hmac);
            }
            catch (FormatException)
            {
                errorReason = "INVALID_PIN";
                return false;
            }

            var expectedMac = HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(_activePin),
                Encoding.UTF8.GetBytes(request.ClientNonce + _serverCertFingerprintHex));

            if (providedMac.Length != expectedMac.Length ||
                !CryptographicOperations.FixedTimeEquals(providedMac, expectedMac))
            {
                errorReason = "INVALID_PIN";
                return false;
            }

            var now = _timeProvider.GetUtcNow();
            var tokenBytes = RandomNumberGenerator.GetBytes(32);
            var issuedToken = Convert.ToHexString(tokenBytes).ToLowerInvariant();
            var deviceName = string.IsNullOrWhiteSpace(request.DeviceName) ? "Android Device" : request.DeviceName.Trim();

            _trustedDevices.RemoveAll(d => string.Equals(d.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
            _trustedDevices.Add(new TrustedDeviceRecord(deviceName, issuedToken, now, now));
            _activePin = null; // Consume one-time PIN
            SavePersistedDevices();

            authToken = issuedToken;
            return true;
        }
    }

    public bool IsAuthorizedToken(string? authToken, string? deviceName = null)
    {
        if (string.IsNullOrWhiteSpace(authToken))
        {
            return false;
        }

        var candidateBytes = Encoding.UTF8.GetBytes(authToken.ToLowerInvariant());

        lock (_sync)
        {
            var matchedIndex = -1;
            for (var i = 0; i < _trustedDevices.Count; i++)
            {
                var storedBytes = Encoding.UTF8.GetBytes(_trustedDevices[i].AuthToken);
                if (storedBytes.Length == candidateBytes.Length &&
                    CryptographicOperations.FixedTimeEquals(storedBytes, candidateBytes))
                {
                    matchedIndex = i;
                }
            }

            if (matchedIndex >= 0)
            {
                var existing = _trustedDevices[matchedIndex];
                var updatedName = string.IsNullOrWhiteSpace(deviceName) ? existing.DeviceName : deviceName.Trim();
                _trustedDevices[matchedIndex] = existing with
                {
                    DeviceName = updatedName,
                    LastSeenUtc = _timeProvider.GetUtcNow(),
                };
                SavePersistedDevices();
                return true;
            }

            return false;
        }
    }

    public void ForgetAllTrustedDevices()
    {
        lock (_sync)
        {
            _trustedDevices.Clear();
            SavePersistedDevices();
        }
    }

    private void LoadPersistedDevices()
    {
        if (string.IsNullOrWhiteSpace(_tokenStorePath) || !File.Exists(_tokenStorePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_tokenStorePath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind == JsonValueKind.String)
                {
                    // Backwards-compatible migration from legacy paired-tokens.json string array
                    var token = elem.GetString();
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        _trustedDevices.Add(new TrustedDeviceRecord("Trusted Android", token.ToLowerInvariant(), now, now));
                    }
                }
                else if (elem.ValueKind == JsonValueKind.Object)
                {
                    var record = elem.Deserialize<TrustedDeviceRecord>();
                    if (record is not null && !string.IsNullOrWhiteSpace(record.AuthToken))
                    {
                        _trustedDevices.Add(record with { AuthToken = record.AuthToken.ToLowerInvariant() });
                    }
                }
            }
        }
        catch (Exception)
        {
            // Ignore unreadable store; user can re-pair.
        }
    }

    private void SavePersistedDevices()
    {
        if (string.IsNullOrWhiteSpace(_tokenStorePath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(_tokenStorePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(_trustedDevices, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_tokenStorePath, json);
    }
}
