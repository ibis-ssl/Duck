using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace Tracker.RuntimeHost;

/// <summary>互換 JSON の優先順と再読込を保ち、観測領域だけは元の JSON の型を検査できるようにする。</summary>
internal sealed class RuntimeHostJsonSource : JsonConfigurationSource
{
    internal RuntimeHostJsonSource(JsonConfigurationSource source)
    {
        Path = source.Path ?? throw new InvalidDataException("互換 JSON のパスが設定されていません。");
        FileProvider = source.FileProvider;
        Optional = source.Optional;
        ReloadOnChange = source.ReloadOnChange;
        ReloadDelay = source.ReloadDelay;
        OnLoadException = source.OnLoadException;
    }

    /// <summary>元のファイル指定を使う JSON プロバイダーを作る。</summary>
    public override IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        EnsureDefaults(builder);
        return new Provider(this);
    }

    internal sealed class Provider(RuntimeHostJsonSource source) : JsonConfigurationProvider(source)
    {
        private const string RegionKey = RuntimeTrackerConfigurationResolver.ObservationRegionKey;
        private const string RegionPrefix = RegionKey + ":";

        internal bool HasInvalidObservationRegion { get; private set; }

        /// <summary>通常の設定と観測領域の構造を同じ読み取り内容から取得する。</summary>
        public override void Load(Stream stream)
        {
            using var contents = new MemoryStream();
            stream.CopyTo(contents);
            using var input = new MemoryStream(contents.GetBuffer(), 0, (int)contents.Length, writable: false);
            base.Load(input);

            var hasSectionValue = Data.TryGetValue(RegionKey, out var sectionValue);
            var hasBounds = Data.Keys.Any(key => key.StartsWith(RegionPrefix, StringComparison.OrdinalIgnoreCase));
            HasInvalidObservationRegion = false;
            if (!hasSectionValue && !hasBounds)
            {
                return;
            }

            // 標準プロバイダーのキーだけでは、空のオブジェクトと明示された null を区別できない。
            contents.Position = 0;
            using var reader = new StreamReader(contents);
            using var document = JsonDocument.Parse(reader.ReadToEnd(), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            HasInvalidObservationRegion = (hasSectionValue && sectionValue is null && hasBounds)
                || HasInvalidShape(document.RootElement);
        }

        private static bool HasInvalidShape(JsonElement settings, string prefix = "")
        {
            foreach (var property in settings.EnumerateObject())
            {
                var key = prefix + property.Name;
                var value = property.Value;
                if (key.Equals(RegionKey, StringComparison.OrdinalIgnoreCase) && value.ValueKind != JsonValueKind.Null)
                {
                    if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Any()
                        || HasInvalidShape(value, RegionPrefix))
                    {
                        return true;
                    }
                }
                else if (key.StartsWith(RegionPrefix, StringComparison.OrdinalIgnoreCase)
                    && value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
                {
                    return true;
                }
                else if (key.Equals(RuntimeTrackerOptions.SectionName, StringComparison.OrdinalIgnoreCase)
                    && value.ValueKind == JsonValueKind.Object && HasInvalidShape(value, key + ":"))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
