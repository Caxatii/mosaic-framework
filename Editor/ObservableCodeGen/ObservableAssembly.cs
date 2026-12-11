using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mosaic.CodeGen
{
    internal static class ObservableAssembly
    {
        internal const string CoreAssembly = "Mosaic.Core";
        private const string Marker = "Mosaic.Core.ObservableAttribute";
        private const string StateType = "Mosaic.Core.ObservableState";
        private const string InterfaceType = "Mosaic.Core.IObservableModel";
        private const string StateField = "<Mosaic.HasObservers>";
        private const string Preserve = "Mosaic.Core.PreserveAttribute";

        internal static (byte[] Pe, byte[] Pdb, List<string> Errors) Rewrite(
            byte[] pe, byte[] pdb, IEnumerable<string> references)
        {
            using var resolver = new ReferenceResolver(references);
            using var peInput = new MemoryStream(pe, writable: false);
            using var pdbInput = pdb != null && pdb.Length != 0 ? new MemoryStream(pdb, writable: false) : null;
            using var assembly = AssemblyDefinition.ReadAssembly(peInput, new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadSymbols = pdbInput != null,
                SymbolStream = pdbInput,
                SymbolReaderProvider = pdbInput != null ? new PortablePdbReaderProvider() : null
            });
            resolver.Register(assembly);

            var module = assembly.MainModule;
            var errors = new List<string>();
            var networkChanged = NetworkGeneration.Rewrite(module, resolver, errors);
            var properties = TypesIn(module.Types).SelectMany(type => type.Properties).Where(IsObservable).ToArray();
            if (properties.Length == 0)
                return networkChanged && errors.Count == 0 ? Save() : (null, null, errors);

            var members = new List<(PropertyDefinition Property, FieldDefinition Backing)>();
            foreach (var property in properties)
            {
                if (property.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == Preserve))
                    continue;

                var backing = AutoPropertyField(property);
                if (backing == null)
                    errors.Add($"MOSAIC [Observable] on {property.DeclaringType.FullName}.{property.Name}: " +
                        "expected a non-virtual instance auto-property on a non-generic class with a getter and an ordinary setter.");
                else
                    members.Add((property, backing));
            }

            if (errors.Count != 0 || members.Count == 0)
                return networkChanged && errors.Count == 0 ? Save() : (null, null, errors);

            var core = module.GetType(StateType) != null ? module : resolver.Resolve(
                module.AssemblyReferences.Single(reference => reference.Name == CoreAssembly)).MainModule;
            var state = core.GetType(StateType);
            var observable = core.GetType(InterfaceType);
            var getOrCreate = module.ImportReference(state.Methods.Single(method => method.Name == "GetOrCreate"));
            var set = module.ImportReference(state.Methods.Single(method => method.Name == "Set"));
            var getState = module.ImportReference(observable.Methods.Single());
            var preserve = module.ImportReference(core.GetType(Preserve).Methods.Single(method => method.IsConstructor));

            foreach (var (property, backing) in members)
            {
                var type = property.DeclaringType;
                var owner = StateOwner(type);
                var field = owner.Fields.FirstOrDefault(candidate => candidate.Name == StateField);
                if (field == null && owner.Module == module)
                {
                    field = new FieldDefinition(StateField, FieldAttributes.Family | FieldAttributes.NotSerialized, module.TypeSystem.Boolean);
                    owner.Fields.Add(field);
                    AddStateAccessor(owner, field, getState, getOrCreate);
                }

                // Unity can supply the original metadata of dependencies to the postprocessor.
                // The root class receives this field when its own assembly is processed.
                var fieldReference = field != null
                    ? module.ImportReference(field)
                    : new FieldReference(StateField, module.TypeSystem.Boolean, module.ImportReference(owner));

                var key = module.Assembly.Name.Name + ":" + type.FullName.Replace('/', '+') + "." + property.Name;
                RewriteSetter(property.SetMethod, backing, fieldReference, set, key);
                property.CustomAttributes.Add(new CustomAttribute(preserve));
            }

            return Save();

            (byte[] Pe, byte[] Pdb, List<string> Errors) Save()
            {
                using var peOutput = new MemoryStream();
                using var pdbOutput = pdbInput != null ? new MemoryStream() : null;
                assembly.Write(peOutput, new WriterParameters
                {
                    WriteSymbols = pdbOutput != null,
                    SymbolStream = pdbOutput,
                    SymbolWriterProvider = pdbOutput != null ? new PortablePdbWriterProvider() : null
                });
                return (peOutput.ToArray(), pdbOutput?.ToArray(), errors);
            }
        }

        private static IEnumerable<TypeDefinition> TypesIn(IEnumerable<TypeDefinition> types)
        {
            foreach (var type in types)
            {
                yield return type;
                foreach (var nested in TypesIn(type.NestedTypes))
                    yield return nested;
            }
        }

        private static bool IsObservable(PropertyDefinition property) =>
            property.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == Marker);

        private static FieldDefinition AutoPropertyField(PropertyDefinition property)
        {
            var type = property.DeclaringType;
            var get = property.GetMethod;
            var set = property.SetMethod;
            if (!type.IsClass || type.IsValueType || type.HasGenericParameters ||
                property.HasParameters || property.PropertyType is PointerType || property.PropertyType is FunctionPointerType ||
                get == null || set == null || !get.HasBody || !set.HasBody || get.IsStatic || set.IsStatic ||
                get.IsVirtual && !get.IsFinal || set.IsVirtual && !set.IsFinal ||
                set.ReturnType is RequiredModifierType)
                return null;

            var backing = type.Fields.FirstOrDefault(field => field.Name == "<" + property.Name + ">k__BackingField" &&
                field.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"));
            if (backing == null)
                return null;

            var setter = set.Body.Instructions.Where(instruction => instruction.OpCode != OpCodes.Nop).ToArray();
            return setter.Length == 4 && setter[0].OpCode == OpCodes.Ldarg_0 &&
                setter[1].OpCode == OpCodes.Ldarg_1 && setter[2].OpCode == OpCodes.Stfld &&
                setter[2].Operand is FieldReference reference && reference.Resolve() == backing &&
                setter[3].OpCode == OpCodes.Ret ? backing : null;
        }

        private static TypeDefinition StateOwner(TypeDefinition type)
        {
            var owner = type;
            for (var next = type.BaseType; next != null && next.FullName != "System.Object";)
            {
                var ancestor = next.Resolve();
                if (ancestor.Properties.Any(IsObservable))
                    owner = ancestor;
                next = ancestor.BaseType;
            }

            return owner;
        }

        private static void AddStateAccessor(TypeDefinition owner, FieldDefinition field, MethodReference contract,
            MethodReference getOrCreate)
        {
            owner.Interfaces.Add(new InterfaceImplementation(contract.DeclaringType));
            var method = new MethodDefinition("<Mosaic.GetObservableState>",
                MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot |
                MethodAttributes.HideBySig, contract.ReturnType);
            method.Overrides.Add(contract);
            owner.Methods.Add(method);

            var il = method.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, field);
            il.Emit(OpCodes.Call, getOrCreate);
            il.Emit(OpCodes.Ret);
        }

        private static void RewriteSetter(MethodDefinition setter, FieldDefinition backing, FieldReference state,
            MethodReference set, string key)
        {
            var typedSet = new GenericInstanceMethod(set);
            typedSet.GenericArguments.Add(backing.FieldType);

            var il = setter.Body.GetILProcessor();
            var original = setter.Body.Instructions[0];
            il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(original, il.Create(OpCodes.Ldfld, state));
            il.InsertBefore(original, il.Create(OpCodes.Brfalse, original));
            il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(original, il.Create(OpCodes.Ldflda, state));
            il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(original, il.Create(OpCodes.Ldflda, backing));
            il.InsertBefore(original, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(original, il.Create(OpCodes.Ldstr, key));
            il.InsertBefore(original, il.Create(OpCodes.Call, typedSet));
            il.InsertBefore(original, il.Create(OpCodes.Ret));
        }

        internal sealed class ReferenceResolver : DefaultAssemblyResolver
        {
            private readonly Dictionary<string, string> _paths;
            private readonly Dictionary<string, AssemblyDefinition> _loaded = new(StringComparer.OrdinalIgnoreCase);

            public ReferenceResolver(IEnumerable<string> paths)
            {
                _paths = paths.Where(File.Exists).GroupBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            }

            public void Register(AssemblyDefinition assembly) => RegisterAssembly(assembly);

            public override AssemblyDefinition Resolve(AssemblyNameReference name)
            {
                if (!_paths.TryGetValue(name.Name, out var path))
                    return base.Resolve(name);
                if (_loaded.TryGetValue(name.Name, out var assembly))
                    return assembly;

                assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this });
                _loaded.Add(name.Name, assembly);
                RegisterAssembly(assembly);
                return assembly;
            }
        }
    }
}
