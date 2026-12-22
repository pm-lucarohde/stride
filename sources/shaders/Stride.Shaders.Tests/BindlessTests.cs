// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text.RegularExpressions;
using Stride.Core.Diagnostics;
using Stride.Shaders.Compilers.SDSL;
using Stride.Shaders.Spirv.Core.Buffers;
using Stride.Shaders.Spirv.Tools;
using Spv = Stride.Shaders.Spirv.Tools.Spv;

namespace Stride.Shaders.Parsers.Tests;

/// <summary>
/// Bindless tables: unbounded arrays of textures (descriptor set 1) and of read-only buffers (set 2), and NonUniformResourceIndex.
/// </summary>
public class BindlessTests : IDisposable
{
    private readonly DirectoryInfo sourceDir = Directory.CreateTempSubdirectory("stride-bindless");

    public void Dispose()
    {
        sourceDir.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    private const string Tables = """
        shader BindlessTables
        {
            stage stream uint3 DispatchThreadId : SV_DispatchThreadID;
            Texture2D<float4> Textures[];
            TextureCube Cubes[];
            ByteAddressBuffer Buffers[];
            StructuredBuffer<float4> Colors[];
            SamplerState Linear;
            RWStructuredBuffer<float4> Output;

            float4 SampleCenter(Texture2D<float4> image)
            {
                return image.SampleLevel(Linear, float2(0.5, 0.5), 0);
            }

            [numthreads(8, 1, 1)]
            void CSMain()
            {
                uint i = streams.DispatchThreadId.x;
                float4 color = Textures[NonUniformResourceIndex(i)].SampleLevel(Linear, float2(0.5, 0.5), 0);
                color += Cubes[NonUniformResourceIndex(i + 1)].SampleLevel(Linear, float3(0, 0, 1), 0);
                color.x += asfloat(Buffers[NonUniformResourceIndex(i)].Load(4));
                color += Colors[NonUniformResourceIndex(i)][2];
                color += SampleCenter(Textures[NonUniformResourceIndex(i + 2)]);
                color += Textures[1].Load(int3(0, 0, 0)) + Colors[0][i];
                Output[i] = color;
            }
        }
        """;

    [Fact]
    public void TablesAreBindingZeroOfDescriptorSetsOneAndTwo()
    {
        var (reflection, disassembly) = Mix("BindlessTables", Tables);

        Assert.Equal(["Textures", "Cubes"], VariablesInSet(disassembly, 1));
        Assert.Equal(["Buffers", "Colors"], VariablesInSet(disassembly, 2));
        Assert.Equal(4, Regex.Matches(disassembly, @"OpDecorate %BindlessTables_(Textures|Cubes|Buffers|Colors)\S* Binding 0\b").Count);
        // The effect binds only its own resources
        Assert.Equal(["Linear", "Output"], reflection.ResourceBindings.Select(binding => binding.RawName.Split('_', '.').Last()).Order());
    }

    // Vulkan reads the resource of an access through a non-uniform index from the operand decorated NonUniform
    [Fact]
    public void NonUniformIndexesMarkTheResourcesTheyReach()
    {
        var (_, disassembly) = Mix("BindlessTables", Tables);
        var nonUniform = Regex.Matches(disassembly, @"OpDecorate %(\S+) NonUniform").Select(m => m.Groups[1].Value).ToHashSet();

        // Every texture sample reads a table element through NonUniformResourceIndex, in SampleCenter too
        var sampledImages = Regex.Matches(disassembly, @"%(\S+) = OpSampledImage %\S+ %(\S+)").ToList();
        Assert.Equal(3, sampledImages.Count);
        Assert.All(sampledImages, m => Assert.True(nonUniform.Contains(m.Groups[1].Value) && nonUniform.Contains(m.Groups[2].Value), m.Value));
        // Buffer reads go through decorated access chains; the uniform accesses stay undecorated
        var bufferChains = Regex.Matches(disassembly, @"%(\S+) = OpAccessChain %\S+ %BindlessTables_(Buffers|Colors)\S* %(\S+)").ToList();
        Assert.Equal(3, bufferChains.Count);
        Assert.Equal(2, bufferChains.Count(m => nonUniform.Contains(m.Groups[1].Value)));
        var uniformTexture = Regex.Match(disassembly, @"%(\S+) = OpAccessChain %\S+ %BindlessTables_Textures\S* %int_1\b");
        Assert.True(uniformTexture.Success);
        Assert.DoesNotContain(uniformTexture.Groups[1].Value, nonUniform);
        Assert.Contains("OpCapability SampledImageArrayNonUniformIndexing", disassembly);
        Assert.Contains("OpCapability StorageBufferArrayNonUniformIndexing", disassembly);
    }

    [Fact]
    public void NonUniformPropagatesThroughLocalsBranchesArithmeticAndValueParams()
    {
        const string code = """
            shader BindlessNonUniformFlow
            {
                Texture2D Textures[];
                ByteAddressBuffer Buffers[];
                SamplerState Linear;
                RWStructuredBuffer<float4> Out;

                float4 FetchByValue(uint index)
                {
                    return Textures[index].SampleLevel(Linear, float2(0.5, 0.5), 0);
                }

                [numthreads(1, 1, 1)]
                void CSMain(uint3 id : SV_DispatchThreadID)
                {
                    uint localIdx = NonUniformResourceIndex(id.x);
                    uint shifted = localIdx + 1u;
                    uint picked = id.y > 0u ? shifted : localIdx;
                    float4 c = FetchByValue(picked);
                    c.x += asfloat(Buffers[localIdx].Load(0));
                    Out[id.x] = c;
                }
            }
            """;

        var (_, disassembly) = Mix("BindlessNonUniformFlow", code);
        var nonUniform = Regex.Matches(disassembly, @"OpDecorate %(\S+) NonUniform\b").Select(m => m.Groups[1].Value).ToHashSet();
        var texChain = Regex.Match(disassembly, @"%(\S+) = OpAccessChain %\S+ %BindlessNonUniformFlow_Textures\S* %(\S+)");
        var bufChain = Regex.Match(disassembly, @"%(\S+) = OpAccessChain %\S+ %BindlessNonUniformFlow_Buffers\S* %(\S+)");
        Assert.True(texChain.Success && nonUniform.Contains(texChain.Groups[1].Value));
        Assert.True(bufChain.Success && nonUniform.Contains(bufChain.Groups[1].Value));
    }

    [Fact]
    public void NonUniformPropagatesThroughReturnsOutParamsStructMembersAndVectors()
    {
        const string code = """
            shader BindlessNonUniformReach
            {
                struct Material { uint TexIdx; uint BufIdx; };

                Texture2D Textures[];
                ByteAddressBuffer Buffers[];
                Texture2D Normals[];
                Texture2D Masks[];
                SamplerState Linear;
                RWStructuredBuffer<float4> Out;

                uint PickIndex(uint i) { return NonUniformResourceIndex(i); }
                void PickOut(uint i, out uint index) { index = NonUniformResourceIndex(i); }

                [numthreads(1, 1, 1)]
                void CSMain(uint3 id : SV_DispatchThreadID)
                {
                    float4 c = Textures[PickIndex(id.x)].SampleLevel(Linear, float2(0.5, 0.5), 0);
                    uint outIdx;
                    PickOut(id.y, outIdx);
                    c.x += asfloat(Buffers[outIdx].Load(0));
                    Material m;
                    m.TexIdx = NonUniformResourceIndex(id.z);
                    m.BufIdx = 0;
                    c += Normals[m.TexIdx].SampleLevel(Linear, float2(0.5, 0.5), 0);
                    uint2 pair = uint2(NonUniformResourceIndex(id.x + 1u), 0u);
                    c += Masks[pair.x].SampleLevel(Linear, float2(0.5, 0.5), 0);
                    Out[id.x] = c;
                }
            }
            """;

        var (_, disassembly) = Mix("BindlessNonUniformReach", code);
        var nonUniform = Regex.Matches(disassembly, @"OpDecorate %(\S+) NonUniform\b").Select(m => m.Groups[1].Value).ToHashSet();
        foreach (var table in new[] { "Textures", "Buffers", "Normals", "Masks" })
        {
            var chain = Regex.Match(disassembly, $@"%(\S+) = OpAccessChain %\S+ %BindlessNonUniformReach_{table}\S* %(\S+)");
            Assert.True(chain.Success && nonUniform.Contains(chain.Groups[1].Value), $"The access to {table} is not NonUniform.");
        }
    }

    [Fact]
    public void BindlessTablesUsedViaHelperOrGetDimensionsAndDynamicUniformIndex()
    {
        const string code = """
            shader BindlessDynamicAndHelper
            {
                Texture2D Textures[];
                ByteAddressBuffer Buffers[];
                SamplerState Linear;
                uint TexIndex;
                uint BufIndex;
                RWStructuredBuffer<float4> Out;

                float4 SampleHelper(Texture2D tex) { return tex.SampleLevel(Linear, float2(0.5, 0.5), 0); }

                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    uint size;
                    Buffers[BufIndex].GetDimensions(size);
                    Out[0] = SampleHelper(Textures[TexIndex]) + float4(size, 0, 0, 0);
                }
            }
            """;

        var (_, disassembly) = Mix("BindlessDynamicAndHelper", code);
        Assert.Contains("OpCapability SampledImageArrayDynamicIndexing", disassembly);
        Assert.Contains("OpCapability StorageBufferArrayDynamicIndexing", disassembly);
    }

    [Theory]
    [InlineData("RWTexture2D<float4> Tables[];")]
    [InlineData("RWByteAddressBuffer Tables[];")]
    [InlineData("AppendStructuredBuffer<float4> Tables[];")]
    [InlineData("ConsumeStructuredBuffer<float4> Tables[];")]
    [InlineData("Buffer<float4> Tables[];")]
    [InlineData("RaytracingAccelerationStructure Tables[];")]
    [InlineData("Texture2D Tables[4];")]
    [InlineData("static Texture2D Tables[];")]
    [InlineData("stream Texture2D Tables[];")]
    [InlineData("rgroup PerMaterial { Texture2D Tables[]; }")]
    public void OnlyUnboundedArraysOfReadOnlyResourcesAreTables(string declaration)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "BindlessInvalid.sdsl"), $$"""
            shader BindlessInvalid
            {
                {{declaration}}
                [numthreads(1, 1, 1)]
                void CSMain()
                {
                }
            }
            """);

        var (ok, log, _, _) = MixCore("BindlessInvalid");
        Assert.False(ok);
        Assert.Contains("SDSL0330", log);
    }

    [Fact]
    public void NonUniformResourceIndexOfAFloatReportsSDSL0324()
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, "BindlessFloatIndex.sdsl"), """
            shader BindlessFloatIndex
            {
                Texture2D Textures[];
                RWStructuredBuffer<float> Output;
                [numthreads(1, 1, 1)]
                void CSMain()
                {
                    Output[0] = NonUniformResourceIndex(1.5);
                }
            }
            """);

        var (ok, log, _, _) = MixCore("BindlessFloatIndex");
        Assert.False(ok);
        Assert.Contains("SDSL0324", log);
        Assert.DoesNotContain("SDSL0330", log);
    }

    private static List<string> VariablesInSet(string disassembly, int set)
        => Regex.Matches(disassembly, $@"OpDecorate %BindlessTables_(\w+?)(\[\d+\])? DescriptorSet {set}\b").Select(m => m.Groups[1].Value).ToList();

    private (EffectReflection Reflection, string Disassembly) Mix(string name, string code)
    {
        File.WriteAllText(Path.Combine(sourceDir.FullName, $"{name}.sdsl"), code);
        var (ok, log, bytecode, reflection) = MixCore(name);
        Assert.True(ok, log);
        var validation = Spv.ValidateBinary(bytecode, targetVulkan: true);
        Assert.True(validation.IsValid, validation.Output);
        return (reflection!, Spv.Dis(SpirvBytecode.CreateFromSpan(bytecode), DisassemblerFlags.Name));
    }

    private (bool Ok, string Log, byte[] Bytecode, EffectReflection? Reflection) MixCore(string name)
    {
        var mixer = new ShaderMixer(new ShaderLoader(sourceDir.FullName));
        var log = new LoggerResult();
        var options = new ShaderMixer.Options(ResourcesRegisterSeparate: false, StripGoogleUserType: true, Direct3DStructuredBufferLayout: true);
        try
        {
            var ok = mixer.MergeSDSL(new ShaderClassSource(name), options, log, out var bytecode, out var reflection, out _, out _);
            return (ok && !log.HasErrors, string.Join(Environment.NewLine, log.Messages.Select(m => m.Text)), bytecode.ToArray(), reflection);
        }
        catch (InvalidOperationException e)
        {
            // A shader that doesn't compile stops the mixer with its errors
            return (false, e.Message, [], null);
        }
    }
}
