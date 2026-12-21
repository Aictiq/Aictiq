using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Aictiq.Api.Mcp;

/// <summary>
/// The SDK's <c>WithResourcesFromAssembly</c>, with the app's serializer options. The SDK
/// overload takes none, so its resources use the SDK's static default options, and
/// Microsoft.Extensions.AI caches each resource's descriptor against those options for the
/// life of the process, together with a callback that holds the app's service provider. In
/// production that is one entry per resource. The integration suite starts an app per test,
/// and the cache (up to 512 entries) kept the first ~128 of them alive. Options owned by the
/// app are cached weakly, so the cache lets an app go when the app goes.
/// </summary>
internal static class McpResources
{
    public static void AddFromAssembly(IServiceCollection services, Assembly assembly, JsonSerializerOptions serializerOptions)
    {
        foreach (var type in assembly.GetTypes().Where(t => t.GetCustomAttribute<McpServerResourceTypeAttribute>() is not null))
        {
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                         .Where(m => m.GetCustomAttribute<McpServerResourceAttribute>() is not null))
            {
                services.AddSingleton(provider =>
                {
                    var options = new McpServerResourceCreateOptions { Services = provider, SerializerOptions = serializerOptions };
                    return method.IsStatic
                        ? McpServerResource.Create(method, target: null, options)
                        : McpServerResource.Create(method, (RequestContext<ReadResourceRequestParams> request) => request.Services is { } scoped
                            ? ActivatorUtilities.CreateInstance(scoped, type)
                            : Activator.CreateInstance(type)!, options);
                });
            }
        }
    }
}
