using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.CompilationPipeline.Common.Diagnostics;
using Unity.CompilationPipeline.Common.ILPostProcessing;

namespace Mosaic.CodeGen
{
    public sealed class ObservablePostProcessor : ILPostProcessor
    {
        public override ILPostProcessor GetInstance() => new ObservablePostProcessor();

        public override bool WillProcess(ICompiledAssembly assembly) =>
            assembly.Name == ObservableAssembly.CoreAssembly ||
            assembly.References.Any(path => Path.GetFileNameWithoutExtension(path) == ObservableAssembly.CoreAssembly);

        public override ILPostProcessResult Process(ICompiledAssembly assembly)
        {
            if (!WillProcess(assembly))
                return null;

            try
            {
                var result = ObservableAssembly.Rewrite(assembly.InMemoryAssembly.PeData,
                    assembly.InMemoryAssembly.PdbData, assembly.References);
                var diagnostics = result.Errors.Select(message => new DiagnosticMessage
                {
                    DiagnosticType = DiagnosticType.Error,
                    MessageData = message
                }).ToList();
                return result.Pe == null && diagnostics.Count == 0
                    ? null
                    : new ILPostProcessResult(result.Pe == null ? null : new InMemoryAssembly(result.Pe, result.Pdb), diagnostics);
            }
            catch (Exception error)
            {
                return new ILPostProcessResult(null, new List<DiagnosticMessage>
                {
                    new DiagnosticMessage
                    {
                        DiagnosticType = DiagnosticType.Error,
                        MessageData = $"MOSAIC could not process {assembly.Name}: {error}"
                    }
                });
            }
        }
    }
}
