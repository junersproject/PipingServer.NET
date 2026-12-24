using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

// Deliberately outside the PipingServer.* namespace tree and without
// `using PipingServer.AspNetCore;`: this file stands in for a consumer
// using the Web SDK implicit usings (which cover the two Microsoft.*
// usings above) and proves AddPipingServer/MapPipingServer are reachable
// without referencing the library namespace. PipingServerOptions is only
// touched through type inference in the configure lambda.
namespace ConsumerNamespaceTests
{
    public class ExtensionNamespaceTests
    {
        [Test]
        public async Task ExtensionsAreReachableWithoutLibraryUsingAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddPipingServer(options => options.WaitingTimeout = null);
            await using var app = builder.Build();
            app.MapPipingServer();
        }

        [Test]
        public async Task ExtensionClassesLiveInConventionalNamespaces()
        {
            await Assert.That(typeof(PipingServerServiceCollectionExtensions).Namespace)
                .IsEqualTo("Microsoft.Extensions.DependencyInjection");
            await Assert.That(typeof(PipingServerEndpointRouteBuilderExtensions).Namespace)
                .IsEqualTo("Microsoft.AspNetCore.Builder");
        }
    }
}
