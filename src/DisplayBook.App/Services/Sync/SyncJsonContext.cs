using System.Text.Json;
using System.Text.Json.Serialization;

namespace DisplayBook.App.Services.Sync;

/// <summary>
/// A reading position as stored in the Realtime Database at <c>users/{uid}/positions/{contentHash}</c>.
/// <see cref="UpdatedAt"/> is milliseconds since the Unix epoch. database.rules.json requires exactly these
/// fields, with these types.
/// </summary>
sealed record RealtimePosition(string ResourceHref, int CharOffset, int Page, int PageCount, long UpdatedAt);

/// <summary>
/// Source-generated metadata for the position <see cref="PositionSyncService"/> PUTs to the Realtime
/// Database. Release builds trim/AOT the app with reflection-based serialization disabled, so the body
/// has to be a declared type with generated metadata rather than an anonymous object. Positions read
/// back are parsed with <see cref="JsonDocument"/> and need nothing here.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RealtimePosition))]
partial class SyncJsonContext : JsonSerializerContext
{
}
