using System.Text;
using System.Text.Json;

namespace Poe.Providers.Additional;

internal static class OllamaInventory
{
    static readonly UTF8Encoding Utf8=new(false,true);

    internal static bool Matches(ReadOnlyMemory<byte> bytes,string tag,string approvedDigest)
    {
        try
        {
            // JsonDocument decodes strings on demand; reject invalid bytes even in unused metadata.
            Utf8.GetCharCount(bytes.Span);
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            if (root.TryGetProperty("error",out _)) return false;
            bool found=false;
            foreach (var item in root.GetProperty("models").EnumerateArray())
            {
                string? name=item.GetProperty("name").GetString();
                string? model=item.GetProperty("model").GetString();
                string? digest=item.GetProperty("digest").GetString();
                // /api/tags uses DisplayShortest for both fields. It never lists a URL,
                // even though Ollama can resolve a scheme-qualified alias in a request.
                if (string.IsNullOrWhiteSpace(name) || name!=model || name.Contains("://",StringComparison.Ordinal) ||
                    digest is not {Length:64} || !digest.All(char.IsAsciiHexDigit)) return false;

                // Ollama's default registry and namespace can spell the same local tag.
                // Only accept the exact enrolled spelling; refuse ambiguous inventory.
                if (!IdentifiesTag(name,tag)) continue;
                if (name!=tag || found || !digest.Equals(approvedDigest,StringComparison.OrdinalIgnoreCase) ||
                    item.TryGetProperty("remote_host",out _) || item.TryGetProperty("remote_model",out _)) return false;
                found=true;
            }
            return found;
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException or KeyNotFoundException) { return false; }
    }

    static bool IdentifiesTag(string name,string tag) =>
        name.Equals(tag,StringComparison.OrdinalIgnoreCase) ||
        name.Equals("library/"+tag,StringComparison.OrdinalIgnoreCase) ||
        name.Equals("registry.ollama.ai/library/"+tag,StringComparison.OrdinalIgnoreCase);
}
