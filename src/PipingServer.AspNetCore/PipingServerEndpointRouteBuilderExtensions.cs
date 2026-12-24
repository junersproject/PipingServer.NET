using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PipingServer.AspNetCore.Internal;

namespace PipingServer.AspNetCore
{
    /// <summary>
    /// Endpoint mapping for the piping server.
    /// </summary>
    public static class PipingServerEndpointRouteBuilderExtensions
    {
        /// <summary>
        /// Maps the piping server endpoints: reserved paths (<c>/</c>,
        /// <c>/noscript</c>, <c>/version</c>, <c>/help</c>, <c>/favicon.ico</c>,
        /// <c>/robots.txt</c>) and a catch-all pipe path where a sender
        /// <c>POST</c>/<c>PUT</c> is streamed to receivers <c>GET</c>ting the
        /// same path. Paths are case-sensitive, as in upstream piping-server.
        /// </summary>
        /// <param name="endpoints">The endpoint route builder.</param>
        /// <param name="pattern">
        /// Optional literal mount prefix such as <c>"/piping"</c>. Reserved
        /// paths and pipe paths are then relative to the prefix.
        /// </param>
        /// <returns>
        /// The route group, so conventions such as
        /// <c>RequireAuthorization()</c> can be applied to the whole mount.
        /// </returns>
        public static RouteGroupBuilder MapPipingServer(
            this IEndpointRouteBuilder endpoints,
            string? pattern = null)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            var prefix = NormalizePattern(pattern);
            var handler = endpoints.ServiceProvider.GetRequiredService<PipingServerHandler>();
            var group = endpoints.MapGroup(prefix);
            // A single catch-all for every method: method dispatch (including
            // upstream-style 405 responses) happens inside the handler, and
            // reserved paths stay case-sensitive instead of inheriting the
            // routing literal comparison.
            group.Map("{**path}", context => handler.HandleAsync(context, prefix));
            return group;
        }

        internal static string NormalizePattern(string? pattern)
        {
            if (string.IsNullOrEmpty(pattern) || pattern == "/")
                return string.Empty;
            if (!pattern.StartsWith('/'))
                throw new ArgumentException("Mount pattern must start with '/'.", nameof(pattern));
            if (pattern.Contains('{') || pattern.Contains('}') || pattern.Contains('*') || pattern.Contains('?'))
                throw new ArgumentException("Mount pattern must be a literal path prefix.", nameof(pattern));
            return pattern.TrimEnd('/');
        }
    }
}
