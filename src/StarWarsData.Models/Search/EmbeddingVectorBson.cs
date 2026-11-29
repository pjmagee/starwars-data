using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace StarWarsData.Models;

/// <summary>Allowed values of <see cref="SettingsOptions.ChunksVectorIndexQuantization"/>.</summary>
public static class VectorIndexQuantization
{
    public const string None = "none";
    public const string Scalar = "scalar";
    public const string Binary = "binary";

    public static bool IsValid(string? value) => value is None or Scalar or Binary;
}

/// <summary>Allowed values of <see cref="SettingsOptions.EmbeddingStorageFormat"/>.</summary>
public static class EmbeddingStorageFormats
{
    /// <summary>Packed little-endian float32 BSON binData vector (subtype 9, dtype 0x27).</summary>
    public const string Float32 = "float32";

    /// <summary>Legacy BSON array of doubles.</summary>
    public const string Double = "double";

    public static bool IsValid(string? value) => value is Float32 or Double;
}

/// <summary>
/// Encodes and decodes the <c>search.chunks.embedding</c> field. Two shapes exist while the
/// spec 047 conversion runs: the legacy array of doubles and the packed float32 binData vector.
/// Atlas Vector Search indexes and queries both (verified on mongot 1.78 / MongoDB 8.3.13).
/// </summary>
public static class EmbeddingVectorBson
{
    /// <summary>Encode <paramref name="vector"/> in the given storage format.</summary>
    public static BsonValue Encode(float[] vector, string format) =>
        format switch
        {
            EmbeddingStorageFormats.Float32 => new BinaryVectorFloat32(vector).ToBsonBinaryData(),
            EmbeddingStorageFormats.Double => new BsonArray(vector.Select(f => (double)f)),
            _ => throw new ArgumentOutOfRangeException(
                nameof(format),
                format,
                $"Unknown embedding storage format; expected '{EmbeddingStorageFormats.Float32}' or '{EmbeddingStorageFormats.Double}'."
            ),
        };

    /// <summary>Decode either stored shape (or null) to a float array.</summary>
    public static float[] Decode(BsonValue? value) =>
        value switch
        {
            null or BsonNull => [],
            BsonArray array => array.Select(v => (float)v.ToDouble()).ToArray(),
            BsonBinaryData { SubType: BsonBinarySubType.Vector } bin => bin.ToBinaryVector<float>().Data.ToArray(),
            _ => throw new FormatException($"Embedding has unsupported BSON type {value.BsonType}."),
        };

    /// <summary>True when the value is already a float32 binData vector.</summary>
    public static bool IsFloat32Vector(BsonValue? value) =>
        value is BsonBinaryData { SubType: BsonBinarySubType.Vector } bin && bin.Bytes.Length > 0 && bin.Bytes[0] == (byte)BinaryVectorDataType.Float32;
}

/// <summary>
/// <c>float[]</c> serializer for <see cref="Entities.ArticleChunk.Embedding"/>: reads the legacy
/// array of doubles and the float32 binData vector, writes float32 binData. The chunk writer
/// re-encodes per <see cref="SettingsOptions.EmbeddingStorageFormat"/>.
/// </summary>
public sealed class EmbeddingVectorSerializer : SerializerBase<float[]>
{
    public override float[] Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args) => EmbeddingVectorBson.Decode(BsonValueSerializer.Instance.Deserialize(context, args));

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, float[] value) =>
        BsonValueSerializer.Instance.Serialize(context, args, EmbeddingVectorBson.Encode(value ?? [], EmbeddingStorageFormats.Float32));
}
