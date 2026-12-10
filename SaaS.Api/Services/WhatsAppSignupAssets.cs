using System.Text.Json;

namespace SaaS.Api.Services;

public static class WhatsAppSignupAssets
{
    public static bool IdValido(string? id)=>!string.IsNullOrWhiteSpace(id)&&id.Length<=64&&id.All(char.IsAsciiDigit);
    public static string[] Contas(string? wabaId,string[]? messagingAccountIds)
    {
        var ids=messagingAccountIds is {Length:>0}? messagingAccountIds : new[]{wabaId??""};
        if(ids.Length>10||ids.Any(id=>!IdValido(id)))return Array.Empty<string>();
        return ids.Distinct(StringComparer.Ordinal).ToArray();
    }
    public static bool CoexistenciaConfirmada(JsonElement info)=>
        info.TryGetProperty("is_on_biz_app",out var app)&&app.ValueKind==JsonValueKind.True
        &&info.TryGetProperty("platform_type",out var platform)&&platform.ValueKind==JsonValueKind.String
        &&platform.GetString()=="CLOUD_API";
}
