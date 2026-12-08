// Copyright (C) 2013 Xtensive LLC.
// All rights reserved.
// For conditions of distribution and use, see license.
// Created by: Denis Krjuchkov
// Created:    2013.08.20

using System.IO;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Xtensive.Orm.Weaver
{
  internal static class FileHelper
  {
    private static readonly byte[] StampFileData = {(byte) 'X'};

    public static string GetDebugSymbolsFile(string file)
    {
      return Path.ChangeExtension(file, ".pdb");
    }

    public static bool HasDebugSymbols(string assemblyFile)
    {
      if (File.Exists(GetDebugSymbolsFile(assemblyFile))) {
        return true;
      }
      // DebugType=embedded: symbols live inside the assembly, there is no .pdb file
      using PEReader peReader = new(File.OpenRead(assemblyFile));
      return peReader.ReadDebugDirectory().Any(e => e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb);
    }

    public static string GetStatusFile(string file)
    {
      return file + ".weaver-status";
    }

    public static string GetStampFile(string file)
    {
      return file + ".weaver-stamp";
    }

    public static string GetBackupFile(string file)
    {
      var directory = Path.GetDirectoryName(file);
      var name = Path.GetFileName(file);
      return Path.Combine(directory, "BeforeWeaving", name);
    }

    public static string ExpandPath(string path)
    {
      return string.IsNullOrEmpty(path) || Path.IsPathRooted(path)
        ? path
        : Path.Combine(Directory.GetCurrentDirectory(), path);
    }

    public static void CopyWithPdb(ProcessorContext context, string sourceFile, string targetFile)
    {
      var targetDirectory = Path.GetDirectoryName(targetFile);
      if (!Directory.Exists(targetDirectory))
        Directory.CreateDirectory(targetDirectory);
      File.Copy(sourceFile, targetFile, true);
      if (context.Configuration.ProcessDebugSymbols) {
        var sourcePdb = GetDebugSymbolsFile(sourceFile);
        // embedded PDB is already part of the copied assembly
        if (File.Exists(sourcePdb)) {
          File.Copy(sourcePdb, GetDebugSymbolsFile(targetFile), true);
        }
      }
    }

    public static void Touch(string file)
    {
      // File.SetLastWriteTimeUtc does not have right precision on Linux before .NET Core 3
      // https://github.com/dotnet/corefx/issues/31379

      using (var stream = File.OpenWrite(file))
        stream.Write(StampFileData);
    }

    public static ModuleDefinition ProcessPdb(ProcessorContext context, string inputFile, bool readWrite)
    {
      var configuration = context.Configuration;
      var readerParameters = new ReaderParameters {
        ReadingMode = ReadingMode.Deferred,
        AssemblyResolver = context.AssemblyResolver,
        MetadataResolver = context.MetadataResolver,
        InMemory = true,
        ReadWrite = readWrite,
        ReadSymbols = configuration.ProcessDebugSymbols,
        // Finds an embedded PDB or a .pdb file next to the assembly. Does not throw if there are no symbols.
        SymbolReaderProvider = configuration.ProcessDebugSymbols ? new DefaultSymbolReaderProvider(throwIfNoSymbol: false) : null
      };

      var targetModule = ModuleDefinition.ReadModule(inputFile, readerParameters);

      if (configuration.ProcessDebugSymbols && !targetModule.HasSymbols) {
        configuration.ProcessDebugSymbols = false;
        context.Logger.Write(MessageCode.WarningDebugSymbolsFileIsNotFound, GetDebugSymbolsFile(inputFile));
      }
      return targetModule;
    }
  }
}
