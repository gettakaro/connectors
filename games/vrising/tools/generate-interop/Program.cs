// Generates the BepInEx interop assemblies offline, with the same steps BepInEx runs on the server's first boot
// (Cpp2IL dummy assemblies, then the Il2CppInterop generator), so CI can compile the plugin without booting a server.
//   generate-interop <GameAssembly.dll> <global-metadata.dat> <unity version> <unity libs dir> <out dir>
using System;
using System.Collections.Generic;
using System.IO;
using AssetRipper.Primitives;
using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.ProcessingLayers;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Runners;
using LibCpp2IL;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 5)
        {
            Console.Error.WriteLine("usage: generate-interop <GameAssembly.dll> <global-metadata.dat> <unity version> <unity libs dir> <out dir>");
            return 2;
        }
        string game = args[0], metadata = args[1], unityLibs = args[3], output = args[4];
        Directory.CreateDirectory(output);

        InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_32);
        InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_64);
        LibCpp2IL.LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
        Cpp2IlApi.InitializeLibCpp2Il(game, metadata, UnityVersion.Parse(args[2]), false);

        var layers = new List<Cpp2IlProcessingLayer> { new AttributeInjectorProcessingLayer() };
        foreach (var layer in layers) layer.PreProcess(Cpp2IlApi.CurrentAppContext, layers);
        foreach (var layer in layers) layer.Process(Cpp2IlApi.CurrentAppContext);
        var assemblies = new AsmResolverDllOutputFormatDefault().BuildAssemblies(Cpp2IlApi.CurrentAppContext);
        LibCpp2IlMain.Reset();
        Cpp2IlApi.CurrentAppContext = null;
        Console.WriteLine("dummy assemblies: " + assemblies.Count);

        Il2CppInteropGenerator.Create(new GeneratorOptions
        {
            GameAssemblyPath = game,
            Source = assemblies,
            OutputDir = output,
            UnityBaseLibsDir = unityLibs,
        }).AddInteropAssemblyGenerator().Run();
        Console.WriteLine("interop assemblies: " + Directory.GetFiles(output, "*.dll").Length);
        return 0;
    }
}
