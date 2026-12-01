using System.Reflection;
using ModelContextProtocol.Server;

namespace Landbridge.Server.Mcp;

public static class McpToolsets
{
    public static McpServerPrimitiveCollection<McpServerTool> Build<T>(T instance) where T : class
    {
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var method in typeof(T).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.GetCustomAttribute<McpServerToolAttribute>() is null)
            {
                continue;
            }

            collection.Add(McpServerTool.Create(method, instance));
        }

        return collection;
    }
}
