using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace TmntSavestates
{
    /// <summary>What a savestate does with the objects of one type. Made once per type, with code generated for it, as a
    /// state holds several hundred thousand objects.</summary>
    sealed class TypePlan
    {
        public Type Type;
        /// <summary>Its contents are in the state (else it's only passed through, or ignored).</summary>
        public bool Saved;
        /// <summary>Calls Walker.Add for each object this one refers to (null: it refers to none).</summary>
        public Action<object, Walker> Visit;
        /// <summary>Copies every saved field from the second object to the first (null for arrays).</summary>
        public Action<object, object> CopyFields;
        /// <summary>A GPU or sound resource: never copied, but it must outlive the states that refer to it.</summary>
        public bool Resource;

        const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static readonly MethodInfo AddMethod = typeof(Walker).GetMethod(nameof(Walker.Add));

        public static TypePlan Create(Type type, Policy policy)
        {
            var plan = new TypePlan { Type = type, Resource = policy.IsResource(type) };
            if (policy.Ignored(type))
                return plan;
            if (typeof(Delegate).IsAssignableFrom(type))
            {
                // (delegates never change; what they call may)
                plan.Visit = VisitDelegate;
                return plan;
            }
            if (type.IsArray)
            {
                plan.Saved = policy.Saves(type);
                var element = type.GetElementType();
                if (policy.Packed(element) && type.GetArrayRank() == 1)
                {
                    plan.MakePacked(type, element);
                    return plan;
                }
                if (!element.IsValueType)
                {
                    if (!element.IsPointer && !policy.NeverReferred(element))
                        plan.Visit = VisitReferences;
                }
                else if (HasReferences(element, policy))
                    plan.Visit = ArrayVisitor(type, element, policy);
                return plan;
            }
            plan.Saved = policy.Saves(type);
            var fields = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                foreach (var f in t.GetFields(Declared))
                    if (policy.FieldVisited(f))
                        fields.Add(f);
            plan.Visit = ObjectVisitor(type, fields, policy);
            if (plan.Saved)
                plan.CopyFields = Copier(type, fields.FindAll(policy.FieldSaved));
            return plan;
        }

        static void VisitDelegate(object o, Walker w)
        {
            var d = (Delegate)o;
            if (d is MulticastDelegate)
            {
                var all = d.GetInvocationList();
                if (all.Length > 1)
                {
                    foreach (var one in all)
                        w.Add(one.Target);
                    return;
                }
            }
            w.Add(d.Target);
        }

        static void VisitReferences(object o, Walker w)
        {
            if (o is object[] a) // (any one-dimensional array of objects)
                for (int i = 0; i < a.Length; i++)
                    w.Add(a[i]);
            else
                foreach (var e in (Array)o)
                    w.Add(e);
        }

        static readonly Dictionary<Type, bool> _hasReferences = new Dictionary<Type, bool>();

        static bool HasReferences(Type valueType, Policy policy)
        {
            if (valueType.IsPrimitive || valueType.IsEnum || valueType.IsPointer)
                return false;
            if (_hasReferences.TryGetValue(valueType, out bool has))
                return has;
            foreach (var f in valueType.GetFields(Declared))
                if (policy.FieldVisited(f) && (f.FieldType.IsValueType ? HasReferences(f.FieldType, policy)
                                                                      : !f.FieldType.IsPointer && !policy.NeverReferred(f.FieldType)))
                {
                    has = true;
                    break;
                }
            return _hasReferences[valueType] = has;
        }

        static DynamicMethod Method(string name, Type type, params Type[] parameters) =>
            new DynamicMethod(name + " " + type.Name, typeof(void), parameters, typeof(TypePlan).Module, true);

        static Action<object, Walker> ObjectVisitor(Type type, List<FieldInfo> fields, Policy policy)
        {
            var method = Method("visit", type, typeof(object), typeof(Walker));
            var il = method.GetILGenerator();
            bool any = false;
            foreach (var f in fields)
                any |= EmitVisit(il, f, policy, () =>
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(type.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, type);
                });
            if (!any)
                return null;
            il.Emit(OpCodes.Ret);
            return (Action<object, Walker>)method.CreateDelegate(typeof(Action<object, Walker>));
        }

        static Action<object, Walker> ArrayVisitor(Type type, Type element, Policy policy)
        {
            if (type.GetArrayRank() != 1)
            {
                // (few and small: through the boxed elements)
                Action<object, Walker> one = null;
                return (o, w) =>
                {
                    one = one ?? Create(element, policy).Visit;
                    if (one != null)
                        foreach (var e in (Array)o)
                            one(e, w);
                };
            }
            var method = Method("visit", type, typeof(object), typeof(Walker));
            var il = method.GetILGenerator();
            var array = il.DeclareLocal(type);
            var i = il.DeclareLocal(typeof(int));
            var item = il.DeclareLocal(element.MakeByRefType());
            Label test = il.DefineLabel(), body = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, type);
            il.Emit(OpCodes.Stloc, array);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, i);
            il.Emit(OpCodes.Br, test);
            il.MarkLabel(body);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldelema, element);
            il.Emit(OpCodes.Stloc, item);
            foreach (var f in element.GetFields(Declared))
                if (policy.FieldVisited(f))
                    EmitVisit(il, f, policy, () => il.Emit(OpCodes.Ldloc, item));
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, i);
            il.MarkLabel(test);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Blt, body);
            il.Emit(OpCodes.Ret);
            return (Action<object, Walker>)method.CreateDelegate(typeof(Action<object, Walker>));
        }

        // walker.Add(<owner>.field), or that for each reference inside it when it's a struct
        static bool EmitVisit(ILGenerator il, FieldInfo f, Policy policy, Action loadOwner)
        {
            var type = f.FieldType;
            if (type.IsPointer)
                return false;
            if (!type.IsValueType)
            {
                if (policy.NeverReferred(type))
                    return false;
                il.Emit(OpCodes.Ldarg_1);
                loadOwner();
                il.Emit(OpCodes.Ldfld, f);
                il.Emit(OpCodes.Call, AddMethod);
                return true;
            }
            if (!HasReferences(type, policy))
                return false;
            bool any = false;
            foreach (var inner in type.GetFields(Declared))
                if (policy.FieldVisited(inner))
                    any |= EmitVisit(il, inner, policy, () =>
                    {
                        loadOwner();
                        il.Emit(OpCodes.Ldflda, f);
                    });
            return any;
        }

        static Action<object, object> Copier(Type type, List<FieldInfo> fields)
        {
            var method = Method("copy", type, typeof(object), typeof(object));
            var il = method.GetILGenerator();
            var cast = type.IsValueType ? OpCodes.Unbox : OpCodes.Castclass;
            LocalBuilder to = null, from = null;
            if (!type.IsValueType)
            {
                to = il.DeclareLocal(type);
                from = il.DeclareLocal(type);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(cast, type);
                il.Emit(OpCodes.Stloc, to);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(cast, type);
                il.Emit(OpCodes.Stloc, from);
            }
            foreach (var f in fields)
            {
                if (type.IsValueType)
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(cast, type);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(cast, type);
                }
                else
                {
                    il.Emit(OpCodes.Ldloc, to);
                    il.Emit(OpCodes.Ldloc, from);
                }
                il.Emit(OpCodes.Ldfld, f);
                il.Emit(OpCodes.Stfld, f);
            }
            il.Emit(OpCodes.Ret);
            return (Action<object, object>)method.CreateDelegate(typeof(Action<object, object>));
        }

        static readonly Func<object, object> _clone =
            (Func<object, object>)Delegate.CreateDelegate(typeof(Func<object, object>),
                typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic));

        // ---- Arrays of small plain objects (a map's tiles): the array and all of their values in one go ----

        sealed class PackedArray
        {
            public Array Elements;
            public int[] Values;
        }

        Action<object, int[]> _pack, _unpack;
        int _packedFields;

        void MakePacked(Type type, Type element)
        {
            var fields = new List<FieldInfo>();
            for (var t = element; t != null && t != typeof(object); t = t.BaseType)
                fields.AddRange(t.GetFields(Declared));
            foreach (var f in fields)
            {
                var v = f.FieldType.IsEnum ? Enum.GetUnderlyingType(f.FieldType) : f.FieldType;
                if (v != typeof(int) && v != typeof(uint) && v != typeof(short) && v != typeof(ushort) && v != typeof(byte) && v != typeof(bool))
                    throw new NotSupportedException(element + "." + f.Name);
            }
            _packedFields = fields.Count;
            _pack = Packer(type, element, fields, true);
            _unpack = Packer(type, element, fields, false);
        }

        // for each element that isn't null: values[i * fields + k] = element.field_k (or the other way round)
        static Action<object, int[]> Packer(Type type, Type element, List<FieldInfo> fields, bool pack)
        {
            var method = Method(pack ? "pack" : "unpack", type, typeof(object), typeof(int[]));
            var il = method.GetILGenerator();
            var array = il.DeclareLocal(type);
            var i = il.DeclareLocal(typeof(int));
            var at = il.DeclareLocal(typeof(int));
            var item = il.DeclareLocal(element);
            Label test = il.DefineLabel(), body = il.DefineLabel(), next = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, type);
            il.Emit(OpCodes.Stloc, array);
            il.Emit(OpCodes.Br, test);
            il.MarkLabel(body);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, item);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Brfalse, next);
            for (int k = 0; k < fields.Count; k++)
            {
                if (pack)
                    il.Emit(OpCodes.Ldarg_1);
                else
                {
                    il.Emit(OpCodes.Ldloc, item);
                    il.Emit(OpCodes.Ldarg_1);
                }
                il.Emit(OpCodes.Ldloc, at);
                il.Emit(OpCodes.Ldc_I4, k);
                il.Emit(OpCodes.Add);
                if (pack)
                {
                    il.Emit(OpCodes.Ldloc, item);
                    il.Emit(OpCodes.Ldfld, fields[k]);
                    il.Emit(OpCodes.Stelem_I4);
                }
                else
                {
                    il.Emit(OpCodes.Ldelem_I4);
                    il.Emit(OpCodes.Stfld, fields[k]);
                }
            }
            il.MarkLabel(next);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, i);
            il.Emit(OpCodes.Ldloc, at);
            il.Emit(OpCodes.Ldc_I4, fields.Count);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, at);
            il.MarkLabel(test);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Blt, body);
            il.Emit(OpCodes.Ret);
            return (Action<object, int[]>)method.CreateDelegate(typeof(Action<object, int[]>));
        }

        bool? _finalized;

        /// <summary>A copy of the object's own contents (not of what it refers to).</summary>
        public object Copy(object o)
        {
            var copy = _clone(o);
            if (_pack != null)
            {
                var packed = new PackedArray { Elements = (Array)copy };
                packed.Values = new int[packed.Elements.Length * _packedFields];
                _pack(o, packed.Values);
                return packed;
            }
            if (_finalized == null)
                _finalized = !Type.IsArray && Type.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null)
                                 ?.DeclaringType != typeof(object);
            if (_finalized.Value) // (a copy is never to clean up what the original owns)
                GC.SuppressFinalize(copy);
            return copy;
        }

        /// <summary>The object's contents as they are in its copy.</summary>
        public void Restore(object o, object copy)
        {
            if (CopyFields != null)
                CopyFields(o, copy);
            else if (copy is PackedArray packed)
            {
                Array.Copy(packed.Elements, (Array)o, packed.Elements.Length);
                _unpack(o, packed.Values);
            }
            else
            {
                var a = (Array)copy;
                Array.Copy(a, (Array)o, a.Length);
            }
        }
    }

    /// <summary>Every object that can be reached from where it starts, each once, in a fixed order.</summary>
    sealed class Walker
    {
        readonly Dictionary<Type, TypePlan> _plans;
        readonly Policy _policy;
        public object[] Objects = new object[1 << 18];
        public TypePlan[] Plans = new TypePlan[1 << 18];
        public int Count;
        int[] _table = new int[1 << 20]; // (open addressing: an object's index + 1)
        int _mask = (1 << 20) - 1;

        public Walker(Policy policy, Dictionary<Type, TypePlan> plans)
        {
            _policy = policy;
            _plans = plans;
        }

        TypePlan PlanOf(Type t)
        {
            if (!_plans.TryGetValue(t, out var plan))
                _plans[t] = plan = TypePlan.Create(t, _policy);
            return plan;
        }

        public void Add(object o)
        {
            if (o == null)
                return;
            int slot = Slot(o);
            if (_table[slot] != 0)
                return;
            var plan = PlanOf(o.GetType());
            if (!plan.Saved && plan.Visit == null && !plan.Resource)
                return;
            if (_policy.IgnoredObject(o))
                return;
            if (Count == Objects.Length)
            {
                Array.Resize(ref Objects, Count * 2);
                Array.Resize(ref Plans, Count * 2);
            }
            Objects[Count] = o;
            Plans[Count] = plan;
            _table[slot] = ++Count;
            if (Count * 2 > _table.Length)
                Grow();
        }

        int Slot(object o)
        {
            int i = (RuntimeHelpers.GetHashCode(o) * -1640531527 >> 4) & _mask;
            while (_table[i] != 0 && !ReferenceEquals(Objects[_table[i] - 1], o))
                i = (i + 1) & _mask;
            return i;
        }

        public bool Contains(object o) => o != null && _table[Slot(o)] != 0;
        public int IndexOf(object o) => o == null ? -1 : _table[Slot(o)] - 1;

        void Grow()
        {
            _table = new int[_table.Length * 2];
            _mask = _table.Length - 1;
            for (int k = 0; k < Count; k++)
            {
                int i = (RuntimeHelpers.GetHashCode(Objects[k]) * -1640531527 >> 4) & _mask;
                while (_table[i] != 0)
                    i = (i + 1) & _mask;
                _table[i] = k + 1;
            }
        }

        /// <summary>Follows every reference from the objects added so far.</summary>
        public void Run()
        {
            for (int i = _visited; i < Count; i++)
            {
                var o = Objects[i];
                Plans[i].Visit?.Invoke(o, this);
            }
            _visited = Count;
        }

        int _visited;
    }
}
