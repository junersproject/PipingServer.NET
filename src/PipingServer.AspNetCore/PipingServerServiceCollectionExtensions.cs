using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PipingServer.AspNetCore.Internal;

namespace PipingServer.AspNetCore
{
    /// <summary>
    /// Service registration for the piping server.
    /// </summary>
    public static class PipingServerServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the piping server rendezvous store and handler.
        /// Pair with <c>MapPipingServer</c> on the endpoint route builder.
        /// Note that the host must allow arbitrarily large request bodies
        /// (for example Kestrel <c>MaxRequestBodySize = null</c>) for
        /// unbounded streams; bodies are streamed through, never stored.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="configure">Optional options configuration.</param>
        /// <returns>The service collection, for chaining.</returns>
        public static IServiceCollection AddPipingServer(
            this IServiceCollection services,
            Action<PipingServerOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(services);
            services.AddOptions<PipingServerOptions>();
            if (configure is not null)
                services.Configure(configure);
            services.TryAddSingleton<RendezvousStore>();
            services.TryAddSingleton<PipingServerHandler>();
            return services;
        }
    }
}
