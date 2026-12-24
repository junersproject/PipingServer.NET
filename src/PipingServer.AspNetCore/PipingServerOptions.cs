using System;
using System.Reflection;

namespace PipingServer.AspNetCore
{
    /// <summary>
    /// Options for the piping server endpoints.
    /// </summary>
    public sealed class PipingServerOptions
    {
        /// <summary>
        /// Version string reported by <c>/version</c>, <c>/help</c> and the index page.
        /// Defaults to the library version.
        /// </summary>
        public string Version { get; set; } = DefaultVersion();

        /// <summary>
        /// How long a sender or receiver may wait for the other side to connect
        /// before the rendezvous is abandoned. <see langword="null"/> (the default)
        /// waits forever, as upstream piping-server does. The timeout only applies
        /// while waiting for the transfer to be established; it never cuts an
        /// established stream.
        /// </summary>
        public TimeSpan? WaitingTimeout { get; set; }

        static string DefaultVersion()
            => DefaultVersion(typeof(PipingServerOptions).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

        internal static string DefaultVersion(string? informational)
        {
            if (string.IsNullOrEmpty(informational))
                return "1.0.0-alpha.2";
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational.Substring(0, plus) : informational;
        }
    }
}
