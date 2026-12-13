using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Firefly.Companion.Memory.V4;

/// <summary>
/// Local bge-small-zh-v1.5 (int8 ONNX, 512-d) on the CPU: CLS pooling + L2
/// normalisation, as recommended for BGE. Single session, serialised calls.
/// </summary>
internal sealed class OnnxEmbeddingProvider : IMemoryEmbeddingProvider, IDisposable
{
    public const string ModelName = "bge-small-zh-v1.5-int8";
    private const int MaxTokens = 256;
    private readonly InferenceSession _session;
    private readonly BertWordPieceTokenizer _tokenizer;
    private readonly bool _needsTokenTypes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private OnnxEmbeddingProvider(string modelPath, string vocabPath)
    {
        SessionOptions options = new()
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 4),
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        _session = new InferenceSession(modelPath, options);
        _tokenizer = new BertWordPieceTokenizer(vocabPath);
        _needsTokenTypes = _session.InputMetadata.ContainsKey("token_type_ids");
    }

    public string PreferredModelName => ModelName;

    public static string DefaultDirectory(string projectRoot) =>
        Path.Combine(projectRoot, ".runtime", "models", "bge-small-zh-v1.5");

    /// <summary>Returns null when the model files are missing or cannot be loaded.</summary>
    public static OnnxEmbeddingProvider? TryCreate(string? directory, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(directory))
        {
            reason = "no model directory";
            return null;
        }
        string model = new[] { "model_int8.onnx", "model_quantized.onnx", "model.onnx" }
            .Select(name => Path.Combine(directory, name))
            .FirstOrDefault(File.Exists) ?? "";
        string vocab = Path.Combine(directory, "vocab.txt");
        if (model.Length == 0 || !File.Exists(vocab))
        {
            reason = $"model files not found in {directory}";
            return null;
        }
        try
        {
            return new OnnxEmbeddingProvider(model, vocab);
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return null;
        }
    }

    public async Task<IReadOnlyList<MemoryEmbedding>> CreateEmbeddingsAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => texts.Select(text => new MemoryEmbedding(Embed(text), ModelName)).ToList(), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public float[] Embed(string text)
    {
        List<int> ids = _tokenizer.Encode(text ?? "", MaxTokens);
        int length = ids.Count;
        DenseTensor<long> inputIds = new([1, length]);
        DenseTensor<long> attention = new([1, length]);
        DenseTensor<long> tokenTypes = new([1, length]);
        for (int i = 0; i < length; i++)
        {
            inputIds[0, i] = ids[i];
            attention[0, i] = 1;
        }
        List<NamedOnnxValue> inputs =
        [
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", attention),
        ];
        if (_needsTokenTypes)
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypes));

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = _session.Run(inputs);
        Tensor<float> hidden = results.First().AsTensor<float>(); // [1, seq, 512]
        int dims = hidden.Dimensions[2];
        float[] vector = new float[dims];
        double norm = 0;
        for (int d = 0; d < dims; d++)
        {
            vector[d] = hidden[0, 0, d]; // CLS token
            norm += vector[d] * vector[d];
        }
        norm = Math.Sqrt(norm);
        if (norm > 0)
        {
            for (int d = 0; d < dims; d++)
                vector[d] = (float)(vector[d] / norm);
        }
        return vector;
    }

    public void Dispose()
    {
        _session.Dispose();
        _gate.Dispose();
    }
}
