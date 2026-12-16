// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_PLATFORM_DESKTOP

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D.Compilers;
using Stride.Core.Diagnostics;
using Stride.Core.Storage;
using Stride.Graphics;
using DxcBuffer = Silk.NET.Direct3D.Compilers.Buffer;

namespace Stride.Shaders.Compiler.Direct3D;

/// <summary>Compiles SM 6.5 HLSL stages and DXR libraries (<c>lib_6_5</c>) to signed DXIL via <c>dxcompiler.dll</c>.</summary>
internal static unsafe class DxcCompiler
{
    private static readonly Guid ClsidDxcCompiler = new("73e22d93-e6ce-47f3-b5bf-f0664f39c1b0");
    private static readonly Lock LoadLock = new();
    private static nint createInstancePtr;
    private static string? loadError;

    /// <summary>Compiles a single SM 6.5 HLSL stage (such as inline ray query or bindless compute) to DXIL.</summary>
    public static ShaderBytecode? CompileStage(string hlslSource, string entryPoint, ShaderStage stage,
                                               EffectCompilerParameters effectParameters, string? sourceName, ILogger log)
    {
        var profile = stage switch
        {
            ShaderStage.Vertex => "vs_6_5",
            ShaderStage.Hull => "hs_6_5",
            ShaderStage.Domain => "ds_6_5",
            ShaderStage.Geometry => "gs_6_5",
            ShaderStage.Pixel => "ps_6_5",
            ShaderStage.Compute => "cs_6_5",
            _ => throw new NotSupportedException($"DXC stage compilation does not support stage {stage}."),
        };

        var dxil = CompileCore(hlslSource, entryPoint, profile, effectParameters, sourceName, log);
        return dxil is null ? null : new ShaderBytecode(stage, ObjectId.FromBytes(dxil), dxil);
    }

    /// <summary>Compiles a DXR shader library (<c>lib_6_5</c>) that exports only its ray tracing shaders.</summary>
    /// <remarks>Helper functions stay internal, so libraries of one pipeline can share their names.</remarks>
    public static byte[]? CompileLibrary(string hlslSource, EffectCompilerParameters effectParameters, string? sourceName, ILogger log)
        => CompileCore(hlslSource, entryPoint: null, targetProfile: "lib_6_5", effectParameters, sourceName, log);

    private static byte[]? CompileCore(string hlslSource, string? entryPoint, string targetProfile,
                                       EffectCompilerParameters effectParameters, string? sourceName, ILogger log)
    {
        if (!EnsureLoaded(out var createInstance, out var error))
        {
            log.Error(error);
            return null;
        }

        IDxcCompiler3* compiler = null;
        IDxcResult* result = null;
        IDxcBlobUtf8* errors = null;
        IDxcBlob* objectBlob = null;
        var utf8 = Encoding.UTF8.GetBytes(hlslSource);

        // The HLSL comes from SPIRV-Cross, so its literal shifts warn without anything a user could change
        var args = new List<string>(12) { "-T", targetProfile, "-HV", "2021", "-Wno-ambig-lit-shift" };
        if (!string.IsNullOrEmpty(entryPoint))
        {
            args.Add("-E");
            args.Add(entryPoint);
        }
        else
        {
            args.Add("-export-shaders-only");
        }
        if (effectParameters.Debug)
        {
            args.Add("-Zi");
            args.Add("-Qembed_debug");
            args.Add("-Od");
        }
        else
        {
            args.Add($"-O{Math.Clamp(effectParameters.OptimizationLevel, 0, 3)}");
        }
        if (!string.IsNullOrEmpty(sourceName))
            args.Add(sourceName);

        var argPtrs = new nint[args.Count];
        try
        {
            var clsidComp = ClsidDxcCompiler;
            var iidComp = IDxcCompiler3.Guid;
            var hr = createInstance(&clsidComp, &iidComp, (void**)&compiler);
            if (hr < 0 || compiler is null)
            {
                log.Error($"DxcCreateInstance(IDxcCompiler3) failed with HRESULT 0x{hr:X8}.");
                return null;
            }

            for (int i = 0; i < args.Count; i++)
                argPtrs[i] = Marshal.StringToHGlobalUni(args[i]);

            fixed (byte* pSource = utf8)
            fixed (nint* pArgs = argPtrs)
            {
                var sourceBuf = new DxcBuffer
                {
                    Ptr = pSource,
                    Size = (nuint)utf8.Length,
                    Encoding = 65001, // CP_UTF8
                };
                var iidResult = IDxcResult.Guid;
                hr = compiler->Compile(&sourceBuf, (char**)pArgs, (uint)args.Count, null, &iidResult, (void**)&result);
                if (hr < 0 || result is null)
                {
                    log.Error($"IDxcCompiler3.Compile({targetProfile}) failed with HRESULT 0x{hr:X8}.");
                    return null;
                }
            }

            var iidUtf8 = IDxcBlobUtf8.Guid;
            if (result->GetOutput(OutKind.Errors, &iidUtf8, (void**)&errors, null) >= 0 && errors is not null && errors->GetStringLength() > 0)
            {
                var msg = Marshal.PtrToStringUTF8((nint)errors->GetStringPointer()) ?? string.Empty;
                int status;
                result->GetStatus(&status);
                if (status < 0)
                {
                    log.Error($"DXC ({targetProfile}) failed:\n{msg}");
                    return null;
                }
                log.Warning($"DXC ({targetProfile}):\n{msg}");
            }

            int compileStatus;
            result->GetStatus(&compileStatus);
            if (compileStatus < 0)
            {
                log.Error($"DXC ({targetProfile}) failed with status 0x{compileStatus:X8}.");
                return null;
            }

            var iidBlob = IDxcBlob.Guid;
            if (result->GetOutput(OutKind.Object, &iidBlob, (void**)&objectBlob, null) < 0 || objectBlob is null || objectBlob->GetBufferSize() == 0)
            {
                log.Error($"DXC ({targetProfile}) produced empty DXIL bytecode.");
                return null;
            }

            return new ReadOnlySpan<byte>(objectBlob->GetBufferPointer(), (int)objectBlob->GetBufferSize()).ToArray();
        }
        finally
        {
            for (int i = 0; i < argPtrs.Length; i++)
            {
                if (argPtrs[i] != 0)
                    Marshal.FreeHGlobal(argPtrs[i]);
            }
            if (objectBlob is not null) objectBlob->Release();
            if (errors is not null) errors->Release();
            if (result is not null) result->Release();
            if (compiler is not null) compiler->Release();
        }
    }

    private static bool EnsureLoaded(out delegate* unmanaged<Guid*, Guid*, void**, int> createInstance, out string error)
    {
        var ptr = Volatile.Read(ref createInstancePtr);
        if (ptr != 0)
        {
            createInstance = (delegate* unmanaged<Guid*, Guid*, void**, int>)ptr;
            error = string.Empty;
            return true;
        }
        lock (LoadLock)
        {
            ptr = Volatile.Read(ref createInstancePtr);
            if (ptr != 0)
            {
                createInstance = (delegate* unmanaged<Guid*, Guid*, void**, int>)ptr;
                error = string.Empty;
                return true;
            }
            if (loadError is not null)
            {
                createInstance = null;
                error = loadError;
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                loadError = "Direct3D 12 ray tracing / bindless DXC compilation requires Windows (dxcompiler.dll and dxil.dll).";
                createInstance = null;
                error = loadError;
                return false;
            }

            var directory = FindDxcDirectory();
            if (directory is null)
            {
                loadError = "Could not find dxcompiler.dll and dxil.dll: set STRIDE_DXC_DIR to their folder, put them next to the application, or install the Windows SDK.";
                createInstance = null;
                error = loadError;
                return false;
            }

            try
            {
                // Load dxil.dll from the same directory first so dxcompiler.dll signs the emitted DXIL container
                NativeLibrary.Load(Path.Combine(directory, "dxil.dll"));
                var dxcompiler = NativeLibrary.Load(Path.Combine(directory, "dxcompiler.dll"));
                var export = NativeLibrary.GetExport(dxcompiler, "DxcCreateInstance");
                Volatile.Write(ref createInstancePtr, export);
                createInstance = (delegate* unmanaged<Guid*, Guid*, void**, int>)export;
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                loadError = $"Failed to load DXC from '{directory}': {ex.Message}";
                createInstance = null;
                error = loadError;
                return false;
            }
        }
    }

    private static string? FindDxcDirectory()
    {
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        var rid = $"win-{arch}";

        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("STRIDE_DXC_DIR"),
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native"),
            Path.GetDirectoryName(typeof(DxcCompiler).Assembly.Location),
        };

        var kits = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "bin");
        if (Directory.Exists(kits))
        {
            // Newest SDK first, by version number rather than by text
            foreach (var versionDir in Directory.GetDirectories(kits, "10.*").OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version()))
                candidates.Add(Path.Combine(versionDir, arch));
        }

        foreach (var dir in candidates)
        {
            if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "dxcompiler.dll")) && File.Exists(Path.Combine(dir, "dxil.dll")))
                return dir;
        }
        return null;
    }
}

#endif
