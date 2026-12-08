// Copyright (C) 2013 Xtensive LLC.
// All rights reserved.
// For conditions of distribution and use, see license.
// Created by: Denis Krjuchkov
// Created:    2013.08.19

using System.IO;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Xtensive.Orm.Weaver.Stages
{
  internal sealed class LoadAssemblyStage : ProcessorStage
  {
    public override ActionResult Execute(ProcessorContext context)
    {
      var configuration = context.Configuration;
      var inputFile = context.InputFile;

      if (string.IsNullOrEmpty(inputFile) || !File.Exists(inputFile)) {
        context.Logger.Write(MessageCode.ErrorInputFileIsNotFound, inputFile);
        return ActionResult.Failure;
      }

      var readerParameters = new ReaderParameters {
        ReadingMode = ReadingMode.Deferred,
        AssemblyResolver = context.AssemblyResolver,
        MetadataResolver = context.MetadataResolver,
        InMemory = true,
        ReadWrite = inputFile==context.OutputFile,
        ReadSymbols = configuration.ProcessDebugSymbols,
        // Finds an embedded PDB or a .pdb file next to the assembly. Does not throw if there are no symbols.
        SymbolReaderProvider = configuration.ProcessDebugSymbols ? new DefaultSymbolReaderProvider(throwIfNoSymbol: false) : null,
      };

      context.TargetModule = ModuleDefinition.ReadModule(inputFile, readerParameters);

      if (configuration.ProcessDebugSymbols && !context.TargetModule.HasSymbols) {
        configuration.ProcessDebugSymbols = false;
        context.Logger.Write(MessageCode.WarningDebugSymbolsFileIsNotFound, FileHelper.GetDebugSymbolsFile(inputFile));
      }

      return ActionResult.Success;
    }
  }
}
