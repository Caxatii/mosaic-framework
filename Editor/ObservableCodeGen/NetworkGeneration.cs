using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Mosaic.CodeGen
{
    /// <summary>Generates exact state IO only for explicitly registered, concrete network types.</summary>
    internal sealed class NetworkGeneration
    {
        private const string Prefix = "<Mosaic.Network";
        private const string Marker = "Mosaic.Core.NetworkSerializableAttribute";
        private readonly ModuleDefinition _module;
        private readonly IAssemblyResolver _resolver;
        private readonly ModuleDefinition _core;
        private readonly TypeDefinition _io;
        private readonly TypeReference _reader;
        private readonly TypeReference _writer;
        private readonly Dictionary<string, Shape> _shapes = new();
        private readonly Dictionary<string, Shape> _values = new();
        private readonly Dictionary<string, MethodReference> _referenceVisitors = new();

        private sealed class Shape
        {
            internal TypeReference Type;
            internal TypeDefinition Definition;
            internal string Leaf;
            internal string Collection;
            internal Shape Element;
            internal Shape Key;
            internal bool Shared;
            internal readonly List<(FieldDefinition Field, Shape Shape)> Fields = new();
            internal string Contract;
            internal MethodDefinition Write;
            internal MethodDefinition Read;
            internal MethodDefinition References;
            internal MethodReference ExternalFactory;
            internal bool IsModel;
        }

        private NetworkGeneration(ModuleDefinition module, IAssemblyResolver resolver)
        {
            _module = module;
            _resolver = resolver;
            _core = module.GetType("Mosaic.Core.NetworkStateIO") != null ? module :
                resolver.Resolve(module.AssemblyReferences.Single(reference => reference.Name == ObservableAssembly.CoreAssembly)).MainModule;
            _io = _core.GetType("Mosaic.Core.NetworkStateIO");
            _writer = module.ImportReference(_io.Methods.Single(method => method.Name == "WriteInt32").Parameters[0].ParameterType);
            _reader = module.ImportReference(_io.Methods.Single(method => method.Name == "ReadInt32").Parameters[0].ParameterType);
        }

        internal static bool Rewrite(ModuleDefinition module, IAssemblyResolver resolver, List<string> errors)
        {
            var calls = Types(module.Types).SelectMany(type => type.Methods).Where(method => method.HasBody)
                .SelectMany(method => method.Body.Instructions.Select(instruction => (Method: method, Instruction: instruction)))
                .Where(call => call.Instruction.Operand is GenericInstanceMethod generic && IsRegistration(generic)).ToArray();
            var marked = Types(module.Types).Where(type => type.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == Marker) &&
                !type.Methods.Any(method => method.Name == Prefix + "Codec>")).ToArray();
            var catalogs = Types(module.Types).SelectMany(type => type.Methods).Where(method => method.HasBody)
                .SelectMany(method => method.Body.Instructions.Select(instruction => (Method: method, Instruction: instruction)))
                .Where(call => call.Instruction.Operand is GenericInstanceMethod generic && generic.DeclaringType.FullName == "Mosaic.Core.NetworkModelCatalog" &&
                    generic.Name == "FromAssembly").ToArray();
            if (calls.Length == 0 && marked.Length == 0 && catalogs.Length == 0) return false;
            var generator = new NetworkGeneration(module, resolver);
            foreach (var catalog in catalogs)
                try { generator.RewriteCatalog(catalog.Method, catalog.Instruction); }
                catch (ArgumentException error) { errors.Add("MOSAIC model catalog: " + error.Message); }
            var roots = new List<(MethodDefinition Method, Instruction Instruction, Shape Shape, bool Kind)>();
            var markedShapes = new List<Shape>();
            foreach (var type in marked)
                try { markedShapes.Add(generator.Describe(type, type.FullName, new HashSet<string>())); }
                catch (ArgumentException error) { errors.Add($"MOSAIC [NetworkSerializable] on {type.FullName}: {error.Message}."); }
            foreach (var call in calls)
            {
                var registration = (GenericInstanceMethod)call.Instruction.Operand;
                var type = registration.GenericArguments[0];
                try
                {
                    if (type.ContainsGenericParameter) throw new ArgumentException("registration requires a concrete type");
                    var kind = type.FullName == "Mosaic.Core.Kind";
                    // Unity may provide dependencies before their own postprocessing. A permission override
                    // can use the codec already supplied by a catalog without inspecting foreign model fields.
                    var definition = type.Resolve();
                    if (!kind && registration.DeclaringType.FullName == "Mosaic.Core.ReplicationPolicy" &&
                        definition.Module != module &&
                        !definition.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == Marker) &&
                        !definition.Methods.Any(method => method.Name == Prefix + "Codec>")) continue;
                    roots.Add((call.Method, call.Instruction, kind ? null : generator.Describe(type, type.FullName, new HashSet<string>()), kind));
                }
                catch (ArgumentException error)
                {
                    errors.Add($"MOSAIC network registration in {call.Method.FullName}: {error.Message}. " +
                        "Use supported state or an explicit custom codec; no fields have been silently omitted.");
                }
            }
            if (errors.Count != 0) return false;
            foreach (var shape in markedShapes) generator.GetFactory(shape);
            foreach (var root in roots) generator.RewriteCall(root.Method, root.Instruction, root.Shape, root.Kind);
            return catalogs.Length != 0 || markedShapes.Count != 0 || roots.Count != 0;
        }

        private void RewriteCatalog(MethodDefinition caller, Instruction instruction)
        {
            var call = (GenericInstanceMethod)instruction.Operand;
            if (call.GenericArguments[0].ContainsGenericParameter || call.GenericArguments[0].Resolve().Module != _module)
                throw new ArgumentException("Declare FromAssembly<TAnchor>() in the anchor's owning assembly.");
            bool IsModel(TypeDefinition type) => type.Interfaces.Any(item => item.InterfaceType.FullName == "Mosaic.Core.IModel" || IsModel(item.InterfaceType.Resolve())) ||
                (type.BaseType != null && IsModel(type.BaseType.Resolve()));
            var models = _module.Types.Where(type => type.IsPublic && type.IsClass && !type.IsAbstract && IsModel(type) && type.FullName != "Mosaic.Core.Kind")
                .OrderBy(type => type.FullName, StringComparer.Ordinal).Select(type => (Type: (TypeReference)type,
                    Shape: Describe(type, type.FullName, new HashSet<string>()))).ToArray();
            var catalog = _core.GetType("Mosaic.Core.NetworkModelCatalog");
            var factory = Method(caller.DeclaringType, Prefix + "Models" + caller.DeclaringType.Methods.Count + ">", _module.ImportReference(catalog));
            var il = factory.Body.GetILProcessor();
            il.Emit(OpCodes.Newobj, _module.ImportReference(catalog.Methods.Single(method => method.IsConstructor)));
            var add = catalog.Methods.Single(method => method.Name == "Add");
            void Register(TypeReference type, MethodReference codec)
            {
                il.Emit(OpCodes.Call, codec); il.Emit(OpCodes.Callvirt, Generic(_module.ImportReference(add), type));
            }
            Register(_module.ImportReference(_core.GetType("Mosaic.Core.Kind")), _module.ImportReference(_core.GetType("Mosaic.Core.NetworkCodecs").Methods.Single(method => method.Name == "get_Kind")));
            foreach (var model in models) Register(model.Type, GetFactory(model.Shape));
            il.Emit(OpCodes.Ret); instruction.OpCode = OpCodes.Call; instruction.Operand = factory;
        }

        private static bool IsRegistration(GenericInstanceMethod method) => method.GenericArguments.Count == 1 &&
            ((method.DeclaringType.FullName == "Mosaic.Core.ReplicationPolicy" && method.Name == "Allow" &&
              method.Parameters.Count == 1) ||
             (method.DeclaringType.FullName == "Mosaic.Core.NetworkCommandSchema" && method.Name == "Register" &&
              method.Parameters.Count == 0) ||
             (method.DeclaringType.FullName == "Mosaic.Core.NetworkProfile" &&
              (((method.Name == "ContinuousInput" || method.Name == "Event") && method.Parameters.Count >= 1 && !method.Parameters[0].ParameterType.Name.StartsWith("NetworkCodec`", StringComparison.Ordinal)) || ((method.Name == "Action" || method.Name == "Event") && method.Parameters.Count == 0))));

        private Shape Describe(TypeReference reference, string path, HashSet<string> active)
        {
            var name = Name(reference);
            if (active.Contains(name)) throw new ArgumentException(path + ": recursive state graphs are unsupported");
            if (_shapes.TryGetValue(name, out var known))
            {
                if (active.Count > 0 && known.IsModel)
                    throw new ArgumentException(path + ": references to another IModel require EntityId, not model graph traversal");
                return known;
            }
            if (active.Count >= 16) throw new ArgumentException(path + ": state nesting exceeds 16 types");
            var shape = new Shape { Type = _module.ImportReference(reference) };
            var leaves = new Dictionary<string, string>
            {
                ["System.Boolean"] = "Boolean", ["System.Byte"] = "Byte", ["System.SByte"] = "SByte",
                ["System.Int16"] = "Int16", ["System.UInt16"] = "UInt16", ["System.Int32"] = "Int32",
                ["System.UInt32"] = "UInt32", ["System.Int64"] = "Int64", ["System.UInt64"] = "UInt64",
                ["System.Char"] = "Char", ["System.Single"] = "Single", ["System.Double"] = "Double",
                ["System.String"] = "String", ["System.Guid"] = "Guid", ["System.Numerics.Vector2"] = "Vector2", ["Mosaic.Core.EntityId"] = "EntityId"
            };
            if (leaves.TryGetValue(reference.FullName, out var leaf))
            {
                shape.Leaf = leaf; shape.Contract = "state-v1:" + name;
                _shapes.Add(name, shape); return shape;
            }
            active.Add(name);
            if (reference is ArrayType array && array.Rank == 1)
            {
                shape.Collection = "Array"; shape.Element = Describe(array.ElementType, path + "[]", active);
                shape.Contract = "array4096(" + shape.Element.Contract + ")";
            }
            else if (reference is GenericInstanceType generic && generic.ElementType.FullName == "System.Collections.Generic.List`1")
            {
                shape.Collection = "List"; shape.Element = Describe(generic.GenericArguments[0], path + "[]", active);
                shape.Contract = "list4096(" + shape.Element.Contract + ")";
            }
            else if (reference is GenericInstanceType nullable && nullable.ElementType.FullName == "System.Nullable`1")
            {
                shape.Collection = "Nullable"; shape.Element = Describe(nullable.GenericArguments[0], path + "?", active);
                shape.Contract = "nullable(" + shape.Element.Contract + ")";
            }
            else if (reference is GenericInstanceType dictionary && dictionary.ElementType.FullName == "System.Collections.Generic.Dictionary`2")
            {
                shape.Collection = "Dictionary"; shape.Key = Describe(dictionary.GenericArguments[0], path + ".key", active);
                shape.Element = Describe(dictionary.GenericArguments[1], path + ".value", active);
                if (shape.Key.Leaf == null) throw new ArgumentException(path + ": dictionary keys require scalar values or EntityId");
                shape.Contract = "dictionary4096(" + shape.Key.Contract + "," + shape.Element.Contract + ")";
            }
            else
            {
                var type = reference.Resolve();
                if (type.CustomAttributes.Any(item => item.AttributeType.FullName == "Mosaic.Core.NetworkReferenceAttribute") ||
                    type.Interfaces.Any(item => item.InterfaceType.Resolve().CustomAttributes.Any(attribute => attribute.AttributeType.FullName == "Mosaic.Core.NetworkReferenceAttribute")))
                {
                    shape.Shared = true; shape.Contract = "shared:" + name;
                    active.Remove(name); _shapes.Add(name, shape); return shape;
                }
                shape.IsModel = type.Interfaces.Any(item => item.InterfaceType.FullName == "Mosaic.Core.IModel");
                if (active.Count > 1 && shape.IsModel)
                    throw new ArgumentException(path + ": references to another IModel require EntityId, not model graph traversal");
                var externalFactory = type.Methods.FirstOrDefault(method => method.Name == Prefix + "Codec>");
                if (type.Module != _module && (externalFactory != null || type.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == Marker)))
                {
                    if (externalFactory != null) shape.ExternalFactory = _module.ImportReference(externalFactory);
                    else
                    {
                        var binary = _core.GetType("Mosaic.Core.NetworkCodecs").Methods.Single(method => method.Name == "Binary");
                        shape.ExternalFactory = new MethodReference(Prefix + "Codec>", Substitute(binary.ReturnType, shape.Type), shape.Type);
                    }
                    shape.Contract = externalFactory?.Body?.Instructions.FirstOrDefault(item => item.OpCode == OpCodes.Ldstr)?.Operand as string ??
                        new NetworkGeneration(type.Module, _resolver).Describe(type, path, new HashSet<string>()).Contract;
                    active.Remove(name); _shapes.Add(name, shape); return shape;
                }
                if (type.IsEnum)
                {
                    var underlying = type.Fields.Single(field => field.Name == "value__").FieldType;
                    shape.Leaf = leaves[underlying.FullName]; shape.Contract = "enum:" + name + ":" + shape.Leaf + "{" +
                        string.Join(";", type.Fields.Where(field => field.HasConstant).OrderBy(field => field.Name, StringComparer.Ordinal)
                            .Select(field => field.Name + "=" + Convert.ToString(field.Constant, System.Globalization.CultureInfo.InvariantCulture))) + "}";
                }
                else
                {
                    if (type.Module != _module)
                        throw new ArgumentException(path + ": add [NetworkSerializable] in the owning library for " + name);
                    if (reference is TypeSpecification || type.HasGenericParameters ||
                        type.IsInterface || type.IsAbstract || (!type.IsValueType && !type.IsSealed) ||
                        type.BaseType == null || (!type.IsValueType && type.BaseType.FullName != "System.Object"))
                        throw new ArgumentException(path + ": unsupported state type " + name +
                            " (expected a local sealed data class or non-generic value type)");
                    shape.Definition = type;
                    if (type.Methods.Any(method => method.IsConstructor && method.Parameters.Count == 2 &&
                        method.Parameters[0].ParameterType.FullName == "System.IO.BinaryReader" && method.Parameters[1].ParameterType.FullName == "System.Boolean"))
                        throw new ArgumentException(path + ": constructor signature (BinaryReader, bool) is reserved for generated restoration");
                    foreach (var field in type.Fields.Where(field => !field.IsStatic && !field.IsNotSerialized)
                                 .OrderBy(field => field.Name, StringComparer.Ordinal))
                        shape.Fields.Add((field, Describe(field.FieldType, path + "." + field.Name, active)));
                    shape.Contract = "state-v1:" + name + (type.IsValueType ? "{" : "?{") +
                        string.Join(";", shape.Fields.Select(field => field.Field.Name + ":" + field.Shape.Contract)) + "}";
                }
            }
            active.Remove(name); _shapes.Add(name, shape); return shape;
        }

        private void RewriteCall(MethodDefinition caller, Instruction instruction, Shape shape, bool kind)
        {
            var original = (GenericInstanceMethod)instruction.Operand;
            var valueType = _module.ImportReference(original.GenericArguments[0]);
            var target = _core.GetType(original.DeclaringType.FullName).Methods.Single(method =>
                method.Name == original.Name && method.HasGenericParameters &&
                method.Parameters.Count == original.Parameters.Count + 1 &&
                method.Parameters[0].ParameterType.Name.StartsWith("NetworkCodec`", StringComparison.Ordinal) &&
                method.Parameters.Skip(1).Select(p => Substitute(p.ParameterType, valueType).FullName)
                    .SequenceEqual(original.Parameters.Select(p => Substitute(p.ParameterType, valueType).FullName)));
            var callTarget = new GenericInstanceMethod(_module.ImportReference(target));
            callTarget.GenericArguments.Add(valueType);
            MethodReference factory;
            if (kind) factory = _module.ImportReference(_core.GetType("Mosaic.Core.NetworkCodecs").Methods.Single(method => method.Name == "get_Kind"));
            else factory = GetFactory(shape);
            var il = caller.Body.GetILProcessor();
            // Keep branches targeting the original call valid and evaluate each argument once.
            var args = original.Parameters.Select(p => new VariableDefinition(Substitute(p.ParameterType, valueType))).ToArray();
            instruction.OpCode = OpCodes.Nop;
            instruction.Operand = null;
            var cursor = instruction;
            void Append(Instruction next) { il.InsertAfter(cursor, next); cursor = next; }
            for (var i = args.Length - 1; i >= 0; i--)
            {
                caller.Body.Variables.Add(args[i]);
                caller.Body.InitLocals = true;
                Append(il.Create(OpCodes.Stloc, args[i]));
            }
            Append(il.Create(OpCodes.Call, factory));
            foreach (var arg in args) Append(il.Create(OpCodes.Ldloc, arg));
            Append(il.Create(OpCodes.Callvirt, callTarget));
        }

        private MethodReference GetFactory(Shape shape)
        {
            if (shape.ExternalFactory != null) return shape.ExternalFactory;
            var existing = shape.Definition.Methods.FirstOrDefault(method => method.Name == Prefix + "Codec>");
            if (existing != null) return existing;
            Emit(shape, shape.Definition); return Factory(shape);
        }

        private Shape Emit(Shape shape, TypeDefinition owner)
        {
            if (shape.Definition == null)
            {
                var key = owner.FullName + "|" + Name(shape.Type);
                if (_values.TryGetValue(key, out var emitted)) return emitted;
                shape = new Shape { Type = shape.Type, Leaf = shape.Leaf, Collection = shape.Collection,
                    Element = shape.Element, Key = shape.Key, Shared = shape.Shared, Contract = shape.Contract, ExternalFactory = shape.ExternalFactory };
                _values.Add(key, shape);
            }
            if (shape.Write != null) return shape;
            var suffix = owner.Methods.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var host = shape.Definition ?? owner;
            shape.Write = Method(host, Prefix + "Write" + suffix + ">", _module.TypeSystem.Void, _writer, shape.Type);
            shape.Read = Method(host, Prefix + "Read" + suffix + ">", shape.Type, _reader);
            var write = shape.Write.Body.GetILProcessor(); var read = shape.Read.Body.GetILProcessor();
            if (shape.Shared)
            {
                write.Emit(OpCodes.Ldarg_0); write.Emit(OpCodes.Ldarg_1); write.Emit(OpCodes.Call, Generic(IO("WriteShared"), shape.Type)); write.Emit(OpCodes.Ret);
                read.Emit(OpCodes.Ldarg_0); read.Emit(OpCodes.Call, Generic(IO("ReadShared"), shape.Type)); read.Emit(OpCodes.Ret); return shape;
            }
            if (shape.ExternalFactory != null)
            {
                MethodReference Embedded(string name)
                {
                    var definition = _module.ImportReference(_core.GetType("Mosaic.Core.NetworkCodec`1").Methods.Single(method => method.Name == name));
                    var codecType = new GenericInstanceType(definition.DeclaringType); codecType.GenericArguments.Add(shape.Type);
                    var method = new MethodReference(name, definition.ReturnType, codecType) { HasThis = true };
                    foreach (var parameter in definition.Parameters) method.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
                    return method;
                }
                write.Emit(OpCodes.Call, shape.ExternalFactory); write.Emit(OpCodes.Ldarg_0); write.Emit(OpCodes.Ldarg_1);
                write.Emit(OpCodes.Callvirt, Embedded("WriteTo")); write.Emit(OpCodes.Ret);
                read.Emit(OpCodes.Call, shape.ExternalFactory); read.Emit(OpCodes.Ldarg_0);
                read.Emit(OpCodes.Callvirt, Embedded("ReadFrom")); read.Emit(OpCodes.Ret); return shape;
            }
            if (shape.Leaf != null)
            {
                write.Emit(OpCodes.Ldarg_0); write.Emit(OpCodes.Ldarg_1); write.Emit(OpCodes.Call, IO("Write" + shape.Leaf)); write.Emit(OpCodes.Ret);
                read.Emit(OpCodes.Ldarg_0); read.Emit(OpCodes.Call, IO("Read" + shape.Leaf)); read.Emit(OpCodes.Ret); return shape;
            }
            if (shape.Collection != null)
            {
                shape.Element = Emit(shape.Element, owner);
                if (shape.Collection == "Dictionary")
                {
                    shape.Key = Emit(shape.Key, owner);
                    GenericInstanceMethod DictionaryMethod(string name)
                    {
                        var method = new GenericInstanceMethod(IO(name)); method.GenericArguments.Add(shape.Key.Type); method.GenericArguments.Add(shape.Element.Type); return method;
                    }
                    var writeDictionary = DictionaryMethod("WriteDictionary"); var readDictionary = DictionaryMethod("ReadDictionary");
                    write.Emit(OpCodes.Ldarg_0); write.Emit(OpCodes.Ldarg_1);
                    Delegate(write, Substitute(writeDictionary.ElementMethod.Parameters[2].ParameterType, shape.Key.Type), shape.Key.Write);
                    Delegate(write, Substitute(writeDictionary.ElementMethod.Parameters[3].ParameterType, shape.Element.Type), shape.Element.Write);
                    write.Emit(OpCodes.Call, writeDictionary); write.Emit(OpCodes.Ret);
                    read.Emit(OpCodes.Ldarg_0);
                    Delegate(read, Substitute(readDictionary.ElementMethod.Parameters[1].ParameterType, shape.Key.Type), shape.Key.Read);
                    Delegate(read, Substitute(readDictionary.ElementMethod.Parameters[2].ParameterType, shape.Element.Type), shape.Element.Read);
                    read.Emit(OpCodes.Call, readDictionary); read.Emit(OpCodes.Ret); return shape;
                }
                var writeValues = Generic(IO("Write" + shape.Collection), shape.Element.Type);
                var readValues = Generic(IO("Read" + shape.Collection), shape.Element.Type);
                write.Emit(OpCodes.Ldarg_0); write.Emit(OpCodes.Ldarg_1);
                Delegate(write, Substitute(writeValues.ElementMethod.Parameters[2].ParameterType, shape.Element.Type), shape.Element.Write);
                write.Emit(OpCodes.Call, writeValues); write.Emit(OpCodes.Ret);
                read.Emit(OpCodes.Ldarg_0);
                Delegate(read, Substitute(readValues.ElementMethod.Parameters[1].ParameterType, shape.Element.Type), shape.Element.Read);
                read.Emit(OpCodes.Call, readValues); read.Emit(OpCodes.Ret); return shape;
            }
            for (var i = 0; i < shape.Fields.Count; i++)
                shape.Fields[i] = (shape.Fields[i].Field, Emit(shape.Fields[i].Shape, host));
            if (!host.IsValueType)
            {
                var present = write.Create(OpCodes.Nop);
                write.Emit(OpCodes.Ldarg_0); write.Emit(OpCodes.Ldarg_1); write.Emit(OpCodes.Call, IO("WriteObject"));
                write.Emit(OpCodes.Brtrue, present); write.Emit(OpCodes.Ret); write.Append(present);
                var readPresent = read.Create(OpCodes.Nop);
                read.Emit(OpCodes.Ldarg_0); read.Emit(OpCodes.Call, IO("ReadBoolean")); read.Emit(OpCodes.Brtrue, readPresent);
                read.Emit(OpCodes.Ldnull); read.Emit(OpCodes.Ret); read.Append(readPresent);
            }
            foreach (var field in shape.Fields)
            {
                write.Emit(OpCodes.Ldarg_0);
                write.Emit(host.IsValueType ? OpCodes.Ldarga : OpCodes.Ldarg, shape.Write.Parameters[1]);
                write.Emit(OpCodes.Ldfld, field.Field); write.Emit(OpCodes.Call, field.Shape.Write);
            }
            write.Emit(OpCodes.Ret);
            var constructor = new MethodDefinition(".ctor", MethodAttributes.Private | MethodAttributes.HideBySig |
                MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, _module.TypeSystem.Void);
            constructor.Parameters.Add(new ParameterDefinition(_reader)); constructor.Parameters.Add(new ParameterDefinition(_module.TypeSystem.Boolean));
            host.Methods.Add(constructor);
            var restore = constructor.Body.GetILProcessor(); restore.Emit(OpCodes.Ldarg_0);
            if (host.IsValueType) restore.Emit(OpCodes.Initobj, host);
            else
            {
                var objectConstructor = host.BaseType.Resolve().Methods.Single(method => method.IsConstructor && !method.IsStatic && method.Parameters.Count == 0);
                restore.Emit(OpCodes.Call, _module.ImportReference(objectConstructor));
            }
            foreach (var field in shape.Fields)
            {
                restore.Emit(OpCodes.Ldarg_0); restore.Emit(OpCodes.Ldarg_1); restore.Emit(OpCodes.Call, field.Shape.Read); restore.Emit(OpCodes.Stfld, field.Field);
            }
            restore.Emit(OpCodes.Ret);
            read.Emit(OpCodes.Ldarg_0); read.Emit(OpCodes.Ldc_I4_0); read.Emit(OpCodes.Newobj, constructor); read.Emit(OpCodes.Ret);
            return shape;
        }

        private MethodReference Factory(Shape shape)
        {
            var host = shape.Definition;
            var existing = host.Methods.FirstOrDefault(method => method.Name == Prefix + "Codec>");
            if (existing != null) return existing;
            var binary = _module.ImportReference(_core.GetType("Mosaic.Core.NetworkCodecs").Methods.Single(method => method.Name == "Binary"));
            var codecType = Substitute(binary.ReturnType, shape.Type);
            var cache = new FieldDefinition(Prefix + "Codec>", FieldAttributes.Private | FieldAttributes.Static, codecType);
            host.Fields.Add(cache);
            var factory = Method(host, Prefix + "Codec>", codecType);
            var il = factory.Body.GetILProcessor(); var ready = il.Create(OpCodes.Ldsfld, cache);
            il.Emit(OpCodes.Ldsfld, cache); il.Emit(OpCodes.Brtrue, ready);
            il.Emit(OpCodes.Ldstr, shape.Contract);
            Delegate(il, Substitute(binary.Parameters[1].ParameterType, shape.Type), shape.Write);
            Delegate(il, Substitute(binary.Parameters[2].ParameterType, shape.Type), shape.Read);
            Delegate(il, Substitute(binary.Parameters[3].ParameterType, shape.Type), EmitReferences(shape, host));
            il.Emit(OpCodes.Call, Generic(binary, shape.Type)); il.Emit(OpCodes.Stsfld, cache);
            il.Append(ready); il.Emit(OpCodes.Ret); return factory;
        }

        private MethodReference EmitReferences(Shape shape, TypeDefinition owner)
        {
            var key = owner.FullName + "|" + Name(shape.Type);
            if (shape.Definition == null && _referenceVisitors.TryGetValue(key, out var existing)) return existing;
            if (shape.Definition != null && shape.References != null) return shape.References;
            var helper = _core.GetType("Mosaic.Core.NetworkEntityReferences");
            var visitEntity = _module.ImportReference(helper.Methods.Single(method => method.Name == "VisitEntityId"));
            var visitorType = _module.ImportReference(visitEntity.Parameters[1].ParameterType);
            var host = shape.Definition ?? owner;
            var method = Method(host, Prefix + "References" + host.Methods.Count + ">", _module.TypeSystem.Void, shape.Type, visitorType);
            if (shape.Definition == null) _referenceVisitors.Add(key, method); else shape.References = method;
            var il = method.Body.GetILProcessor();
            if (shape.Shared) { il.Emit(OpCodes.Ret); return method; }
            if (shape.ExternalFactory != null)
            {
                var definition = _module.ImportReference(_core.GetType("Mosaic.Core.NetworkCodec`1").Methods.Single(value => value.Name == "VisitEntityReferences"));
                var codec = new GenericInstanceType(definition.DeclaringType); codec.GenericArguments.Add(shape.Type);
                var invoke = new MethodReference(definition.Name, _module.TypeSystem.Void, codec) { HasThis = true };
                foreach (var parameter in definition.Parameters) invoke.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
                il.Emit(OpCodes.Call, shape.ExternalFactory); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, invoke);
            }
            else if (shape.Leaf == "EntityId")
            { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Call, visitEntity); }
            else if (shape.Collection != null)
            {
                var definition = helper.Methods.Single(value => value.Name == "Visit" + shape.Collection);
                var invoke = new GenericInstanceMethod(_module.ImportReference(definition));
                il.Emit(OpCodes.Ldarg_0);
                if (shape.Collection == "Dictionary")
                {
                    invoke.GenericArguments.Add(shape.Key.Type); invoke.GenericArguments.Add(shape.Element.Type);
                    Delegate(il, Substitute(definition.Parameters[1].ParameterType, shape.Key.Type), EmitReferences(shape.Key, host));
                    Delegate(il, Substitute(definition.Parameters[2].ParameterType, shape.Element.Type), EmitReferences(shape.Element, host));
                }
                else
                {
                    invoke.GenericArguments.Add(shape.Element.Type);
                    Delegate(il, Substitute(definition.Parameters[1].ParameterType, shape.Element.Type), EmitReferences(shape.Element, host));
                }
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Call, invoke);
            }
            else if (shape.Leaf == null)
            {
                if (!shape.Definition.IsValueType)
                {
                    var present = il.Create(OpCodes.Nop);
                    il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brtrue, present); il.Emit(OpCodes.Ret); il.Append(present);
                }
                foreach (var field in shape.Fields)
                {
                    if (shape.Definition.IsValueType) il.Emit(OpCodes.Ldarga_S, method.Parameters[0]); else il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, _module.ImportReference(field.Field)); il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Call, EmitReferences(field.Shape, host));
                }
            }
            il.Emit(OpCodes.Ret); return method;
        }

        private MethodReference IO(string name) => _module.ImportReference(_io.Methods.Single(method => method.Name == name));
        private GenericInstanceMethod Generic(MethodReference method, TypeReference type)
        { var result = new GenericInstanceMethod(method); result.GenericArguments.Add(type); return result; }
        private TypeReference Substitute(TypeReference type, TypeReference value)
        {
            if (type is GenericParameter) return value;
            if (type is GenericInstanceType generic)
            {
                var result = new GenericInstanceType(_module.ImportReference(generic.ElementType));
                foreach (var argument in generic.GenericArguments) result.GenericArguments.Add(Substitute(argument, value));
                return result;
            }
            return _module.ImportReference(type);
        }
        private void Delegate(ILProcessor il, TypeReference type, MethodReference method)
        {
            var constructor = new MethodReference(".ctor", _module.TypeSystem.Void, type) { HasThis = true };
            constructor.Parameters.Add(new ParameterDefinition(_module.TypeSystem.Object));
            constructor.Parameters.Add(new ParameterDefinition(_module.TypeSystem.IntPtr));
            il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Ldftn, method); il.Emit(OpCodes.Newobj, constructor);
        }
        private static MethodDefinition Method(TypeDefinition owner, string name, TypeReference result, params TypeReference[] arguments)
        {
            var method = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, result);
            foreach (var argument in arguments) method.Parameters.Add(new ParameterDefinition(argument));
            owner.Methods.Add(method); return method;
        }
        private static string Name(TypeReference type) => type is GenericInstanceType generic
            ? generic.ElementType.FullName + "[" + string.Join(",", generic.GenericArguments.Select(Name)) + "]" : type.FullName.Replace('/', '+');
        private static IEnumerable<TypeDefinition> Types(IEnumerable<TypeDefinition> types)
        {
            foreach (var type in types) { yield return type; foreach (var nested in Types(type.NestedTypes)) yield return nested; }
        }
    }
}
