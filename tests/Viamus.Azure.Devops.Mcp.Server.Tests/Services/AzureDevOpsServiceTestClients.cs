using System.Reflection;
using Microsoft.VisualStudio.Services.WebApi;
using Viamus.Azure.Devops.Mcp.Server.Services;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Services;

internal static class AzureDevOpsServiceTestClients
{
    public static void RegisterClient<T>(AzureDevOpsService service, T client) where T : VssHttpClientBase
    {
        // Use the SDK's client cache so the service still resolves the selected organization.
        var context = typeof(AzureDevOpsService).GetMethod("GetOrganizationContext", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, null)!;
        var connection = (VssConnection)context.GetType().GetProperty("Connection")!.GetValue(context)!;
        var connectionType = typeof(VssConnection);
        var serviceIdentifier = connectionType.GetMethod("GetServiceIdentifier", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(connection, [typeof(T)])!;
        var keyType = connectionType.GetNestedType("ClientCacheKey", BindingFlags.NonPublic)!;
        var key = Activator.CreateInstance(keyType, [typeof(T), serviceIdentifier])!;
        var cache = (System.Collections.IDictionary)connectionType.GetField("m_cachedTypes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        cache[key] = client;
    }
}
