namespace Otomo.Speech;

/// <summary>One Whisper model of the catalog (spec 29 §4.2): a ggml file with a pinned size and SHA-256.</summary>
public sealed record LocalSpeechModel(string Id, string FileName, long SizeBytes, string Sha256);

/// <summary>
/// The local models otomo offers (spec 29 §4.2), from <c>ggerganov/whisper.cpp</c> on Hugging Face (MIT), all
/// multilingual. The list only grows; an ID keeps its file.
/// </summary>
public sealed class LocalSpeechModelCatalog(IReadOnlyList<LocalSpeechModel> models)
{
    public static LocalSpeechModelCatalog BuiltIn { get; } = new(
    [
        new("tiny", "ggml-tiny.bin", 77_691_713, "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"),
        new("base", "ggml-base.bin", 147_951_465, "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"),
        new("small", "ggml-small-q5_1.bin", 190_085_487, "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb"),
        new("medium", "ggml-medium-q5_0.bin", 539_212_467, "19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f"),
        new("large-v3-turbo", "ggml-large-v3-turbo-q5_0.bin", 574_041_195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2"),
    ]);

    public IReadOnlyList<LocalSpeechModel> Models { get; } = models;

    public LocalSpeechModel? Find(string id) => Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal));
}
