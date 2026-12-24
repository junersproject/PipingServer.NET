using System;
using System.Globalization;
using System.Net;

namespace PipingServer.Tool
{
    /// <summary>Command-line options, compatible with upstream piping-server.</summary>
    internal sealed record CliOptions
    {
        public bool Help { get; init; }
        public bool Version { get; init; }
        public IPAddress? Host { get; init; }
        public bool HostIsLocalhost { get; init; }
        public int HttpPort { get; init; } = 8080;
        public bool EnableHttps { get; init; }
        public int? HttpsPort { get; init; }
        public string? KeyPath { get; init; }
        public string? CrtPath { get; init; }
    }

    internal static class CliParser
    {
        public const string Usage = """
            Options:
              --help          Show help                                            [boolean]
              --version       Show version number                                  [boolean]
              --host          Bind address (e.g. 127.0.0.1, ::1)                    [string]
              --http-port     Port of HTTP server                            [default: 8080]
              --enable-https  Enable HTTPS                        [boolean] [default: false]
              --https-port    Port of HTTPS server                                  [number]
              --key-path      Private key path                                      [string]
              --crt-path      Certification path                                    [string]
            """;

        public static bool TryParse(string[] args, out CliOptions options, out string? error)
        {
            options = new CliOptions();
            error = null;
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                var equals = arg.IndexOf('=');
                var name = equals >= 0 ? arg.Substring(0, equals) : arg;
                var inlineValue = equals >= 0 ? arg.Substring(equals + 1) : null;

                string? Value()
                {
                    if (inlineValue is not null)
                        return inlineValue;
                    return i + 1 < args.Length ? args[++i] : null;
                }

                bool TryBool(out bool value)
                {
                    value = true;
                    if (inlineValue is not null)
                        return bool.TryParse(inlineValue, out value);
                    // yargs also accepts a space-separated value:
                    // --enable-https true / false
                    if (i + 1 < args.Length && bool.TryParse(args[i + 1], out var spaced))
                    {
                        value = spaced;
                        i++;
                    }
                    return true;
                }

                bool TryPort(string optionName, out int port)
                {
                    var raw = Value();
                    if (raw is not null &&
                        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                        port is >= 0 and <= 65535)
                        return true;
                    port = 0;
                    return false;
                }

                switch (name)
                {
                    case "--help":
                        if (!TryBool(out var help)) { error = "--help is a boolean option."; return false; }
                        options = options with { Help = help };
                        break;
                    case "--version":
                        if (!TryBool(out var version)) { error = "--version is a boolean option."; return false; }
                        options = options with { Version = version };
                        break;
                    case "--enable-https":
                        if (!TryBool(out var enableHttps)) { error = "--enable-https is a boolean option."; return false; }
                        options = options with { EnableHttps = enableHttps };
                        break;
                    case "--host":
                    {
                        var raw = Value();
                        if (raw is null || !TryParseHost(raw, out var host, out var isLocalhost))
                        {
                            error = "--host requires a bind address (e.g. 127.0.0.1, ::1).";
                            return false;
                        }
                        options = options with { Host = host, HostIsLocalhost = isLocalhost };
                        break;
                    }
                    case "--http-port":
                        if (!TryPort("--http-port", out var httpPort)) { error = "--http-port requires a port number (0-65535)."; return false; }
                        options = options with { HttpPort = httpPort };
                        break;
                    case "--https-port":
                        if (!TryPort("--https-port", out var httpsPort)) { error = "--https-port requires a port number (0-65535)."; return false; }
                        options = options with { HttpsPort = httpsPort };
                        break;
                    case "--key-path":
                    {
                        var raw = Value();
                        if (string.IsNullOrEmpty(raw)) { error = "--key-path requires a path."; return false; }
                        options = options with { KeyPath = raw };
                        break;
                    }
                    case "--crt-path":
                    {
                        var raw = Value();
                        if (string.IsNullOrEmpty(raw)) { error = "--crt-path requires a path."; return false; }
                        options = options with { CrtPath = raw };
                        break;
                    }
                    default:
                        error = $"Unknown option: {arg}";
                        return false;
                }
            }
            if (options.EnableHttps)
            {
                if (options.HttpsPort is null) { error = "--https-port is required with --enable-https."; return false; }
                if (options.KeyPath is null) { error = "--key-path is required with --enable-https."; return false; }
                if (options.CrtPath is null) { error = "--crt-path is required with --enable-https."; return false; }
            }
            return true;
        }

        static bool TryParseHost(string raw, out IPAddress? host, out bool isLocalhost)
        {
            isLocalhost = raw == "localhost";
            host = raw switch
            {
                // ListenLocalhost binds both loopbacks, like upstream's
                // Node listen("localhost").
                "localhost" => null,
                "*" or "+" => null,
                _ => IPAddress.TryParse(raw, out var parsed) ? parsed : null,
            };
            return raw is "localhost" or "*" or "+" || host is not null;
        }
    }
}
