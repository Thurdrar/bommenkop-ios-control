global using JsonSerializer = Bommenkop.AotJson;
global using JsonContent = Bommenkop.AotJsonContent;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Bommenkop;

// The cloud executable is fully native. Its JSON contracts use generated metadata;
// the same shared deployment code continues to use normal JSON on the desktop.
internal static class AotJson
{
    public static T? Deserialize<T>(ReadOnlySpan<byte> data, JsonSerializerOptions? options = null) =>
        System.Text.Json.JsonSerializer.Deserialize(data, Type<T>());
    public static T? Deserialize<T>(string data, JsonSerializerOptions? options = null) =>
        System.Text.Json.JsonSerializer.Deserialize(data, Type<T>());
    public static byte[] SerializeToUtf8Bytes<T>(T value, JsonSerializerOptions? options = null) =>
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, value?.GetType() ?? typeof(T), WorkerJsonContext.Default);
    public static string Serialize<T>(T value, JsonSerializerOptions? options = null) =>
        System.Text.Json.JsonSerializer.Serialize(value, value?.GetType() ?? typeof(T), WorkerJsonContext.Default);
    public static JsonTypeInfo<T> Type<T>() => (JsonTypeInfo<T>)(WorkerJsonContext.Default.GetTypeInfo(typeof(T))
        ?? throw new InvalidDataException("An unsupported cloud JSON contract was requested."));
}
internal static class AotJsonExtensions
{
    public static T? Deserialize<T>(this JsonElement element, JsonSerializerOptions options) => AotJson.Deserialize<T>(element.GetRawText());
}
internal static class AotJsonContent
{
    public static HttpContent Create<T>(T value, JsonSerializerOptions? options = null) =>
        new StringContent(AotJson.Serialize(value), Encoding.UTF8, "application/json");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(WorkerConnection))]
[JsonSerializable(typeof(CloudRequest))]
[JsonSerializable(typeof(CloudState))]
[JsonSerializable(typeof(CloudScan))]
[JsonSerializable(typeof(CloudPlan))]
[JsonSerializable(typeof(RecoveryMessage))]
[JsonSerializable(typeof(CloudDeploymentResult))]
[JsonSerializable(typeof(SavedScan))]
[JsonSerializable(typeof(DeploymentPlan))]
[JsonSerializable(typeof(DeploymentJournal))]
[JsonSerializable(typeof(DeploymentOutcome))]
[JsonSerializable(typeof(WorkspaceCatalog))]
[JsonSerializable(typeof(PublishedRelease))]
[JsonSerializable(typeof(PublishRequest))]
[JsonSerializable(typeof(LauncherRelease))]
[JsonSerializable(typeof(DiscoveryPage))]
[JsonSerializable(typeof(Dictionary<string, MrVersion>))]
[JsonSerializable(typeof(List<MrVersion>))]
[JsonSerializable(typeof(MrProject[]))]
[JsonSerializable(typeof(MrProject))]
[JsonSerializable(typeof(MrVersion))]
[JsonSerializable(typeof(ModrinthHashLookup))]
[JsonSerializable(typeof(ModrinthUpdateLookup))]
[JsonSerializable(typeof(ServerFolderRequest))]
[JsonSerializable(typeof(ServerRenameRequest))]
[JsonSerializable(typeof(ServerDeleteRequest))]
[JsonSerializable(typeof(ServerPowerRequest))]
[JsonSerializable(typeof(List<string[]>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(string))]
internal partial class WorkerJsonContext : JsonSerializerContext { }
