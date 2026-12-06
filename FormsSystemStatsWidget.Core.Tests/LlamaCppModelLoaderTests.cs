using System;
using System.IO;
using System.Linq;
using FormsSystemStatsWidget.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FormsSystemStatsWidget.Core.Tests;

[TestClass]
public sealed class LlamaCppModelLoaderTests : IDisposable
{
    private readonly string _modelsDir = Path.Combine(Path.GetTempPath(), "fsswidget_test_models_" + Guid.NewGuid().ToString("N"));

    public LlamaCppModelLoaderTests()
    {
        Directory.CreateDirectory(_modelsDir);
        LlamaCppModelLoader.GgufModelsDirectory = _modelsDir;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_modelsDir, true);
        }
        catch
        {
            // best effort
        }
    }

    private static void CreateGgufFile(string dir, string fileName, int sizeMb)
    {
        string path = Path.Combine(dir, fileName);
        using var stream = File.Create(path);
        byte[] chunk = new byte[1024 * 1024];
        for (int i = 0; i < sizeMb; i++)
        {
            stream.Write(chunk);
        }
    }

    [TestMethod]
    public void Multipart_HfStyle_IsGroupedIntoOneModel()
    {
        string rootDir = Path.Combine(_modelsDir, "Qwen4-35B-A3B-UD-IQ1_M");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M-00001-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M-00002-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "mmproj-F16.gguf", 1);

        var models = LlamaCppModelLoader.GetModels();

        Assert.AreEqual(1, models.Count);
        var model = models[0];
        Assert.AreEqual("Qwen4-35B-A3B-UD-IQ1_M", model.Name);
        Assert.IsTrue(model.IsMultipart);
        Assert.AreEqual(2, model.ModelFilePaths.Count);
        // Parts in numeric order
        Assert.IsTrue(model.ModelFilePaths[0].EndsWith("00001-of-00002.gguf"));
        Assert.IsTrue(model.ModelFilePaths[1].EndsWith("00002-of-00002.gguf"));
        Assert.IsNotNull(model.MmprojFilePath);
        Assert.IsTrue(model.MmprojFilePath!.EndsWith("mmproj-F16.gguf"));
        Assert.AreEqual("Qwen4-35B-A3B-UD-IQ1_M [Multipart (00001-of-00002)]", model.DisplayName);
    }

    [TestMethod]
    public void Multipart_SpaceStyle_IsGroupedIntoOneModel()
    {
        string rootDir = Path.Combine(_modelsDir, "Qwen4-35B-A3B-UD-IQ1_M");
        Directory.CreateDirectory(rootDir);
        // Space-separated part token (as seen on the user's workstation)
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00001-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00002-of-00002.gguf", 2);

        var models = LlamaCppModelLoader.GetModels();

        Assert.AreEqual(1, models.Count);
        var model = models[0];
        Assert.AreEqual("Qwen4-35B-A3B-UD-IQ1_M", model.Name);
        Assert.IsTrue(model.IsMultipart);
        Assert.AreEqual(2, model.ModelFilePaths.Count);
    }

    [TestMethod]
    public void Multipart_PartStyle_IsGroupedIntoOneModel()
    {
        string rootDir = Path.Combine(_modelsDir, "gemma-4-12b-q8_0");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "gemma-4-12b-q8_0-part0001-0002.gguf", 2);
        CreateGgufFile(rootDir, "gemma-4-12b-q8_0-part0002-0002.gguf", 2);
        CreateGgufFile(rootDir, "gemma-4-12b-mmproj.gguf", 1);

        var models = LlamaCppModelLoader.GetModels();

        Assert.AreEqual(1, models.Count);
        var model = models[0];
        Assert.AreEqual("gemma-4-12b-q8_0", model.Name);
        Assert.IsTrue(model.IsMultipart);
        Assert.AreEqual(2, model.ModelFilePaths.Count);
        Assert.IsNotNull(model.MmprojFilePath);
    }

    [TestMethod]
    public void SingleFile_WithMmproj_IsOneModel()
    {
        string rootDir = Path.Combine(_modelsDir, "gemma-4-coder-v6");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "gemma-4-coder-v6.gguf", 2);
        CreateGgufFile(rootDir, "gemma-4-coder-v6-mmproj.gguf", 1);

        var models = LlamaCppModelLoader.GetModels();

        Assert.AreEqual(1, models.Count);
        var model = models[0];
        Assert.AreEqual("gemma-4-coder-v6", model.Name);
        Assert.IsFalse(model.IsMultipart);
        Assert.AreEqual(1, model.ModelFilePaths.Count);
        Assert.IsNotNull(model.MmprojFilePath);
    }

    [TestMethod]
    public void MtpSubDir_IsDetected()
    {
        string rootDir = Path.Combine(_modelsDir, "Qwen4-35B-A3B-UD-IQ1_M");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M-00001-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M-00002-of-00002.gguf", 2);
        string mtpDir = Path.Combine(rootDir, "mtp");
        Directory.CreateDirectory(mtpDir);
        CreateGgufFile(mtpDir, "Qwen4-35B-A3B-UD-IQ1_M-mtp.gguf", 1);

        var models = LlamaCppModelLoader.GetModels();

        Assert.AreEqual(1, models.Count);
        Assert.AreEqual(mtpDir, models[0].MtpDir);
        Assert.IsNull(models[0].DSparkDir);
    }

    [TestMethod]
    public void DSparkSubDir_IsDetected()
    {
        string rootDir = Path.Combine(_modelsDir, "some-model");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "some-model.gguf", 2);
        string dsparkDir = Path.Combine(rootDir, "dspark");
        Directory.CreateDirectory(dsparkDir);
        CreateGgufFile(dsparkDir, "some-model-dspark.gguf", 1);

        var models = LlamaCppModelLoader.GetModels();

        Assert.AreEqual(1, models.Count);
        Assert.IsNull(models[0].MtpDir);
        Assert.AreEqual(dsparkDir, models[0].DSparkDir);
    }

    [TestMethod]
    public void ResolveModelRootDir_ByDisplayName()
    {
        string rootDir = Path.Combine(_modelsDir, "Qwen4-35B-A3B-UD-IQ1_M");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00001-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00002-of-00002.gguf", 2);

        string? resolved = LlamaCppModelLoader.ResolveModelRootDir("Qwen4-35B-A3B-UD-IQ1_M [Multipart (00001-of-00002)]");

        Assert.IsNotNull(resolved);
        Assert.AreEqual(Path.GetFullPath(rootDir), Path.GetFullPath(resolved!));
    }

    [TestMethod]
    public void ResolveModelRootDir_ByPartFileName()
    {
        string rootDir = Path.Combine(_modelsDir, "Qwen4-35B-A3B-UD-IQ1_M");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00001-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00002-of-00002.gguf", 2);

        // As reported by llama-server /v1/models (part file name)
        string? resolved = LlamaCppModelLoader.ResolveModelRootDir("Qwen4-35B-A3B-UD-IQ1_M 00001-of-00002");

        Assert.IsNotNull(resolved);
        Assert.AreEqual(Path.GetFullPath(rootDir), Path.GetFullPath(resolved!));
    }

    [TestMethod]
    public void GetModelWeightFiles_ReturnsPartsInOrder()
    {
        string rootDir = Path.Combine(_modelsDir, "Qwen4-35B-A3B-UD-IQ1_M");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M-00002-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M-00001-of-00002.gguf", 2);

        var parts = LlamaCppModelLoader.GetModelWeightFiles(rootDir);

        Assert.AreEqual(2, parts.Count);
        Assert.IsTrue(parts[0].EndsWith("00001-of-00002.gguf"));
        Assert.IsTrue(parts[1].EndsWith("00002-of-00002.gguf"));
    }

    [TestMethod]
    public void Multipart_Debug_HfStyle()
    {
        string rootDir = Path.Combine(_modelsDir, "Qwen4-35B-A3B-UD-IQ1_M");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M-00001-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M-00002-of-00002.gguf", 2);

        var weightFiles = LlamaCppModelLoader.GetModelWeightFiles(rootDir);
        string detail = string.Join("; ", weightFiles.Select(Path.GetFileName));
        Assert.AreEqual(2, weightFiles.Count, $"Expected 2 weight files, got {weightFiles.Count}: {detail}");

        // Debug: check what GroupMultipartFiles returns
        var (baseName, ordered) = LlamaCppModelLoader.GroupMultipartFilesForTest(weightFiles);
        string orderedDetail = string.Join(",", ordered.Select(Path.GetFileName));
        
        // Debug: check TryParseTrailingPart for each file
        string debug = string.Join("; ", weightFiles.Select(f =>
        {
            string name = Path.GetFileNameWithoutExtension(f);
            var partInfo = LlamaCppModelLoader.TryParseTrailingPart(name);
            if (partInfo == null) return $"{name} -> NULL";
            return $"{name} -> part={partInfo.Value.PartNumber} total={partInfo.Value.Total} token='{partInfo.Value.Token}'";
        }));
        
        Assert.IsNotNull(baseName, $"BaseName was null. Debug: {debug}");
        Assert.AreEqual("Qwen4-35B-A3B-UD-IQ1_M", baseName, $"BaseName was: {baseName}. Debug: {debug}");
    }

    [TestMethod]
    public void SanitizeModelId_PartFileName_ReturnsBaseName()
    {
        string rootDir = Path.Combine(_modelsDir, "Qwen4-35B-A3B-UD-IQ1_M");
        Directory.CreateDirectory(rootDir);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00001-of-00002.gguf", 2);
        CreateGgufFile(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00002-of-00002.gguf", 2);

        // Simulate what llama-server reports: a full path to the first part
        string partPath = Path.Combine(rootDir, "Qwen4-35B-A3B-UD-IQ1_M 00001-of-00002.gguf");
        string? name = LlamaOllamaBridge.SanitizeModelIdForTest(partPath);

        Assert.AreEqual("Qwen4-35B-A3B-UD-IQ1_M", name);
    }
}
