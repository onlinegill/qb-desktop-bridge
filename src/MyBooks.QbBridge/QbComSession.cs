using System.Runtime.InteropServices;

namespace MyBooks.QbBridge;

public sealed class QbComException(string step, string message, Exception? inner = null)
    : Exception($"QuickBooks COM [{step}]: {message}", inner)
{
    public string Step { get; } = step;
}

/// <summary>
/// Late-bound session with the QuickBooks Desktop SDK's QBXMLRP2
/// RequestProcessor COM object. Late binding (dynamic) means the build
/// needs no SDK type library; the two enum constants below were verified
/// against a live QuickBooks 24 SDK (see their comment). Connection
/// falls back from OpenConnection2 to the older OpenConnection on any
/// failure. Everything else (request XML, paging, mapping) is tested
/// pure in the Core library.
///
/// Conversation: OpenConnection2 → BeginSession → ProcessRequest (many)
/// → EndSession → CloseConnection. The first ProcessRequest triggers
/// QuickBooks' application authorisation dialog; the user approves there.
/// </summary>
public sealed class QbComSession : IDisposable
{
    private const string ProgId = "QBXMLRP2.RequestProcessor";

    // Verified against a live QuickBooks 24 SDK (interop QBXMLRP2 enums on
    // disk: unknown=0, localQBD=1, remoteQBD=2, localQBDLaunchUI=3,
    // remoteQBOE=4) and parity with a known-good extractor on the same
    // machine, which passes OpenConnection2(appId, appName, 1) and
    // BeginSession(file, 2). Passing 0 or 2 as the connection type fails
    // instantly with HRESULT 0x8004042F on QB 24.
    private const int QbFileOpenDoNotCare = 2;
    private const int QbLocalConnection = 1;

    private readonly string _appName;
    private readonly string _appId;
    private readonly string _qbXmlVersion;
    private dynamic? _rp;
    private string? _ticket;
    private bool _ended;

    public QbComSession(string appName, string appId, string qbXmlVersion)
    {
        _appName = appName;
        _appId = appId;
        _qbXmlVersion = qbXmlVersion;
    }

    public void Connect(string companyFile)
    {
        var type = Type.GetTypeFromProgID(ProgId);
        if (type is null)
        {
            throw new QbComException("create",
                "Cannot create QBXMLRP2.RequestProcessor — the QuickBooks Desktop SDK is not installed on this machine (or QuickBooks cannot be reached).");
        }

        object? instance;
        try
        {
            instance = Activator.CreateInstance(type);
        }
        catch (Exception ex)
        {
            throw new QbComException("create", "Failed to create QBXMLRP2.RequestProcessor.", ex);
        }
        _rp = instance ?? throw new QbComException("create", "QBXMLRP2.RequestProcessor creation returned nothing.");

        try
        {
            // Signature is (appId, appName, connType) — Intuit's samples and
            // known-good extractors all pass appId (or "") first.
            try
            {
                _rp.OpenConnection2(_appId, _appName, QbLocalConnection);
            }
            catch (Exception)
            {
                // Fall back to the older two-argument surface on ANY failure
                // (missing method on old SDKs, connection-type rejection on
                // new ones) — same pattern known-good extractors use.
                _rp.OpenConnection(_appId, _appName);
            }
        }
        catch (Exception ex) when (ex is not QbComException)
        {
            throw new QbComException("open", "OpenConnection failed.", ex);
        }

        try
        {
            try
            {
                _ticket = _rp.BeginSession(companyFile ?? "", QbFileOpenDoNotCare) as string;
            }
            catch (Exception)
            {
                // Mode 0 fallback (single-user), mirroring known-good
                // extractors: some SDK/file-mode combinations reject
                // DoNotCare first and accept this.
                _ticket = _rp.BeginSession(companyFile ?? "", 0) as string;
            }
        }
        catch (Exception ex)
        {
            throw new QbComException("begin-session", "BeginSession failed. Is QuickBooks running with a company file open?", ex);
        }
        if (string.IsNullOrEmpty(_ticket))
        {
            throw new QbComException("begin-session", "BeginSession returned no ticket.");
        }
    }

    /// <summary>Send one qbXML request and return the raw response string.</summary>
    public string Execute(string requestXml, string step)
    {
        if (_rp is null || string.IsNullOrEmpty(_ticket))
        {
            throw new QbComException(step, "Session is not connected.");
        }

        var attempts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_qbXmlVersion)) attempts.Add(_qbXmlVersion);
        // No "" attempt: an empty qbxml version is rejected outright
        // (0x80040423 on QB 24) and only wastes a round trip.
        foreach (var fallback in new[] { "13.0", "12.0", "8.0" })
        {
            if (!attempts.Contains(fallback)) attempts.Add(fallback);
        }

        Exception? lastError = null;
        for (var i = 0; i < attempts.Count; i++)
        {
            try
            {
                // QBXMLRP2's ProcessRequest takes exactly (ticket, request) —
                // the qbXML version travels in the request's own
                // <?qbxml version="…"?> declaration, not a third argument.
                // (Passing a third argument throws on every call.)
                var result = _rp.ProcessRequest(_ticket, WithVersion(requestXml, attempts[i]));
                var response = result?.ToString() ?? "";
                var isLast = i == attempts.Count - 1;
                if (isLast) return response;
                // Retry other versions only when the response looks like an
                // error complaining about the version.
                if (!LooksSuccessful(response) && MentionsVersion(response)) continue;
                return response;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (i == attempts.Count - 1) break;
            }
        }
        throw new QbComException(step, "ProcessRequest failed on every qbXML version attempt.", lastError);
    }

    /// <summary>Rewrite the `&lt;?qbxml version="…"?&gt;` declaration value, if present.</summary>
    private static string WithVersion(string requestXml, string version)
    {
        const string marker = "<?qbxml version=\"";
        var start = requestXml.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return requestXml;
        var valueStart = start + marker.Length;
        var valueEnd = requestXml.IndexOf('"', valueStart);
        if (valueEnd < 0) return requestXml;
        return string.Concat(requestXml.AsSpan(0, valueStart), version, requestXml.AsSpan(valueEnd));
    }

    private static bool LooksSuccessful(string response) =>
        response.Contains("statusCode=\"0\"", StringComparison.Ordinal);

    private static bool MentionsVersion(string response) =>
        response.IndexOf("version", StringComparison.OrdinalIgnoreCase) >= 0;

    public void Dispose()
    {
        if (_rp is null) return;
        try
        {
            if (!_ended && !string.IsNullOrEmpty(_ticket))
            {
                try { _rp.EndSession(_ticket); } catch { /* best effort */ }
                _ended = true;
            }
            try { _rp.CloseConnection(); } catch { /* best effort */ }
        }
        finally
        {
            if (Marshal.IsComObject(_rp))
            {
                Marshal.ReleaseComObject(_rp);
            }
            _rp = null;
            _ticket = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
}
