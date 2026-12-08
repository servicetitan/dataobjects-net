using System.IO;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Xtensive.Orm.Weaver.Stages
{
  internal sealed class TransformAssemblyStage : ProcessorStage
  {
    public override bool CanExecute(ProcessorContext context)
    {
      return true;
    }

    public override ActionResult Execute(ProcessorContext context)
    {
      var configuration = context.Configuration;
      var inputFile = context.InputFile;
      var outputFile = inputFile;

      if (string.IsNullOrEmpty(inputFile) || !File.Exists(inputFile)) {
        context.Logger.Write(MessageCode.ErrorInputFileIsNotFound, inputFile);
        return ActionResult.Failure;
      }

      if (configuration.ProcessDebugSymbols) {
        var debugSymbolsFile = FileHelper.GetDebugSymbolsFile(inputFile);
        if (!FileHelper.HasDebugSymbols(inputFile)) {
          configuration.ProcessDebugSymbols = false;
          context.Logger.Write(MessageCode.WarningDebugSymbolsFileIsNotFound, debugSymbolsFile);
        }
      }

      var targetModule = FileHelper.ProcessPdb(context, inputFile, readWrite: true);

      if (context.Configuration.MakeBackup)
        FileHelper.CopyWithPdb(context, inputFile, FileHelper.GetBackupFile(inputFile));

      var writerParameters = new WriterParameters(){
        WriteSymbols = configuration.ProcessDebugSymbols
      };

      var strongNameKey = configuration.StrongNameKey;
      if (!string.IsNullOrEmpty(strongNameKey)) {
        if (File.Exists(strongNameKey))
          writerParameters.StrongNameKeyBlob = File.ReadAllBytes(strongNameKey);
        else {
          context.Logger.Write(MessageCode.ErrorStrongNameKeyIsNotFound);
          return ActionResult.Failure;
        }
      }
      targetModule.Write(outputFile, writerParameters);

      context.TranformationPerformed = true;
      return ActionResult.Success;
    }
  }
}
