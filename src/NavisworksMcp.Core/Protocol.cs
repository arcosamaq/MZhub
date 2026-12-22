#nullable enable
using System;

namespace NavisworksMcp.Core
{
    /// <summary>
    /// Wire contract between the MCP server and the Navisworks add-in: one connection per request,
    /// one line of UTF-8 JSON each way.
    /// Request:  {"id","method","params"}
    /// Response: {"id","ok":true,"result"} or {"id","ok":false,"error":{"code","message"}}
    /// </summary>
    public static class BridgeProtocol
    {
        public const int Version = 1;
        public const string PipePrefix = "navisworks-mcp-";

        public static string PipeNameFor(int processId) => PipePrefix + processId;

        public static bool TryParsePipeName(string name, out int processId)
        {
            processId = 0;
            return name.StartsWith(PipePrefix, StringComparison.Ordinal)
                && int.TryParse(name.Substring(PipePrefix.Length), out processId);
        }

        /// <summary>Navisworks API major 21 is the 2024 release, 23 is 2026, and so on.</summary>
        public static int ReleaseYear(int apiMajor) => apiMajor + 2003;
    }

    public static class ErrorCodes
    {
        public const string InvalidArgument = "invalid_argument";
        public const string NotFound = "not_found";
        public const string Ambiguous = "ambiguous";
        public const string NoDocument = "no_document";
        public const string Unsupported = "unsupported";
        public const string Conflict = "conflict";
        public const string Busy = "navisworks_busy";
        public const string NotConnected = "not_connected";
        public const string Timeout = "timeout_outcome_unknown";
        public const string NotVerified = "not_verified";
        public const string ApiError = "navisworks_api_error";
    }

    /// <summary>An expected failure that carries a stable code to the caller.</summary>
    public class BridgeException : Exception
    {
        public string Code { get; }
        public BridgeException(string code, string message, Exception? inner = null) : base(message, inner) { Code = code; }
        public static BridgeException Invalid(string message) => new BridgeException(ErrorCodes.InvalidArgument, message);
    }
}
