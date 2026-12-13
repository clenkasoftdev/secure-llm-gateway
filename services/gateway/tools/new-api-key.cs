// Generates a new API key and the configuration entry for it.
//
// Usage (from services/gateway):
//   export API_KEY_PEPPER=<the gateway's pepper, base64>
//   dotnet run tools/new-api-key.cs -- <client-id>
//
// The KEY is printed once: hand it to the client, it is not stored anywhere.
// The CONFIG ENTRY holds only the key ID and the HMAC hash; it is safe to store in configuration.
// Algorithm and format must match ApiKeyHasher and ApiKeyFormat (pinned by ApiKeyTests).

using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
{
    Console.Error.WriteLine("Usage: dotnet run tools/new-api-key.cs -- <client-id>");
    return 2;
}

var pepperBase64 = Environment.GetEnvironmentVariable("API_KEY_PEPPER");
if (string.IsNullOrEmpty(pepperBase64))
{
    Console.Error.WriteLine("Set API_KEY_PEPPER to the gateway's pepper (base64). New pepper: openssl rand -base64 32");
    return 2;
}

var pepper = Convert.FromBase64String(pepperBase64);
if (pepper.Length < 32)
{
    Console.Error.WriteLine("API_KEY_PEPPER must decode to at least 32 bytes.");
    return 2;
}

// Cryptographically secure randomness only: Random/Guid are not suitable for secrets.
var keyId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
var secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
var hash = Convert.ToHexStringLower(HMACSHA256.HashData(pepper, Encoding.UTF8.GetBytes(secret)));

// Utf8JsonWriter instead of JsonSerializer: dotnet run on a single .cs file enables Native AOT
// analysis by default, and reflection-based serialization is not AOT-safe. The writer is, and
// it still escapes the client ID correctly (quotes, backslashes, control characters).
var entry = new ArrayBufferWriter<byte>();
using (var json = new Utf8JsonWriter(entry, new JsonWriterOptions { Indented = true }))
{
    json.WriteStartObject();
    json.WriteString("KeyId", keyId);
    json.WriteString("ClientId", args[0]);
    json.WriteString("SecretHash", hash);
    json.WriteEndObject();
}

Console.WriteLine("API key (give to the client, shown only once):");
Console.WriteLine($"  slg_{keyId}.{secret}");
Console.WriteLine();
Console.WriteLine("Configuration entry for Authentication:ApiKeys:Keys:");
Console.WriteLine(Encoding.UTF8.GetString(entry.WrittenSpan));
return 0;
