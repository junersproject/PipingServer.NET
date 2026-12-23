using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;

namespace PipingServer.Core.Pipes
{
    public static class CompletableStreamExtensions
    {
        // Sender headers forwarded to receivers, as in upstream piping-server.
        // Anything else (including server-set receiver headers such as
        // Access-Control-Allow-Origin, X-Content-Type-Options and
        // X-Robots-Tag) is not copied, so a sender cannot overwrite them.
        static readonly ISet<string> ForwardHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "content-type",
            "content-length",
            "content-disposition",
            "x-piping",
        };
        public static void SetHeaders(this IEnumerable<IPipelineStreamResult> Responses, IHeaderDictionary Headers)
        {
            foreach (var r in Responses)
                if (r.Headers is IHeaderDictionary _Headers)
                    foreach (var kv in Headers)
                        if (ForwardHeaders.Contains(kv.Key))
                            _Headers[kv.Key] = kv.Value;
        }
    }
}
