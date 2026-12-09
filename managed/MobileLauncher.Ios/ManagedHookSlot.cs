using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace MobileLauncher.Ios;

/// <summary>
/// Thread-safe immutable delegate chain backing managed On_* hooks in No-JIT (interpreter) mode.
/// Published chains are swapped atomically via Volatile.Read/Write so in-flight calls never race.
/// </summary>
public sealed class ManagedHookSlot
{
    private static readonly ConcurrentDictionary<string, ManagedHookSlot> Slots = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Type> Prepared = new(StringComparer.Ordinal);

    private readonly List<Delegate> _hooks = new();
    private Delegate? _original;
    private Func<Delegate, Delegate, Delegate>? _link;
    private Delegate? _current;
    private Action<Delegate?>? _publish;

    public static ManagedHookSlot For(string key) =>
        Slots.GetOrAdd(key, static _ => new ManagedHookSlot());

    public Delegate? Current => Volatile.Read(ref _current);

    public bool IsBound
    {
        get
        {
            lock (_hooks)
            {
                return _original is not null;
            }
        }
    }

    public void Bind(Delegate target, Func<Delegate, Delegate, Delegate> createLink) =>
        BindPublished(target, createLink, null);

    public void BindPublished(
        Delegate target,
        Func<Delegate, Delegate, Delegate> createLink,
        Action<Delegate?>? update)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(createLink);

        lock (_hooks)
        {
            _original = target;
            _link = createLink;
            _publish = update;
            Publish();
        }
    }

    /// <summary>
    /// Registers a Cecil-generated binder type for a prepared target method.
    /// Its static Initialize() runs lazily on the first Add() call.
    /// </summary>
    public static void RegisterPrepared(string key, Type binder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(binder);
        Prepared[key] = binder;
    }

    public static bool IsPrepared(string key) =>
        Prepared.ContainsKey(key) || (Slots.TryGetValue(key, out var slot) && slot.IsBound);

    public static void Add(string key, Delegate hook)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(hook);

        var slot = For(key);
        lock (slot._hooks)
        {
            if (slot._original is null && Prepared.TryGetValue(key, out var binder))
            {
                var initialize = binder.GetMethod("Initialize", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                    ?? throw new MissingMethodException(binder.FullName, "Initialize");
                try
                {
                    initialize.Invoke(null, null);
                }
                catch (TargetInvocationException ex) when (ex.InnerException is not null)
                {
                    ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
            }

            if (slot._original is null)
            {
                throw new InvalidOperationException("ManagedHookSlot '" + key + "' is not bound.");
            }

            slot.Change(hook, add: true);
        }
    }

    public static void Remove(string key, Delegate hook)
    {
        if (string.IsNullOrWhiteSpace(key) || hook is null)
        {
            return;
        }

        if (Slots.TryGetValue(key, out var slot))
        {
            slot.Change(hook, add: false);
        }
    }

    public static void ClearAll()
    {
        foreach (var slot in Slots.Values)
        {
            lock (slot._hooks)
            {
                slot._hooks.Clear();
                slot.Publish();
            }
        }
    }

    /// <summary>Clears all slots and prepared registrations (for isolated test runs).</summary>
    public static void ResetAll()
    {
        ClearAll();
        Slots.Clear();
        Prepared.Clear();
    }

    /// <summary>Entry point for Cecil-rewritten Terraria.ModLoader.MonoModHooks.Add.</summary>
    public static void AddForMethod(MethodBase? orig, Delegate? hook)
    {
        ArgumentNullException.ThrowIfNull(orig);
        ArgumentNullException.ThrowIfNull(hook);

        string fullKey = FormatKey(orig);
        if (IsPrepared(fullKey))
        {
            Add(fullKey, hook);
            return;
        }

        string shortKey = FormatShortKey(orig);
        if (IsPrepared(shortKey))
        {
            Add(shortKey, hook);
            return;
        }

        string message =
            "No-JIT mode: MonoModHooks.Add target '" + fullKey + "' is not prepared for managed hooking. " +
            "Enable JIT (StikDebug/TrollStore) to run mods requiring arbitrary runtime detours.";
        Console.Error.WriteLine("[iOS No-JIT] " + message);
        throw new PlatformNotSupportedException(message);
    }

    /// <summary>Entry point for removing a hook registered via AddForMethod.</summary>
    public static void RemoveForMethod(MethodBase? orig, Delegate? hook)
    {
        if (orig is null || hook is null)
        {
            return;
        }

        string fullKey = FormatKey(orig);
        if (Slots.ContainsKey(fullKey))
        {
            Remove(fullKey, hook);
            return;
        }

        string shortKey = FormatShortKey(orig);
        if (Slots.ContainsKey(shortKey))
        {
            Remove(shortKey, hook);
        }
    }

    /// <summary>Entry point for Cecil-rewritten Terraria.ModLoader.MonoModHooks.Modify.</summary>
    public static void SkipModify(MethodBase? orig, Delegate? callback)
    {
        string target = orig is not null ? FormatKey(orig) : "<unknown>";
        throw new PlatformNotSupportedException(
            "[iOS compatibility] Unsupported IL hook (MonoModHooks.Modify) for " + target + "; original method unchanged.");
    }

    /// <summary>Adapts an arbitrary delegate to a compatible target delegate type when linking chains.</summary>
    public static Delegate AdaptDelegate(Delegate source, Type targetDelegateType)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(targetDelegateType);

        if (targetDelegateType.IsInstanceOfType(source))
        {
            return source;
        }

        return Delegate.CreateDelegate(targetDelegateType, source.Target, source.Method);
    }

    /// <summary>
    /// Fallback invoker when a mod registers a custom hook delegate type (e.g. On_Main.hook_*)
    /// whose first parameter is a distinct custom orig_* delegate type.
    /// </summary>
    public static object? InvokeCustomHook(Delegate prev, Delegate hook, object?[] args)
    {
        var hookParams = hook.Method.GetParameters();
        var callArgs = new object?[args.Length + 1];
        callArgs[0] = hookParams.Length > 0 ? AdaptDelegate(prev, hookParams[0].ParameterType) : prev;
        Array.Copy(args, 0, callArgs, 1, args.Length);
        try
        {
            return hook.DynamicInvoke(callArgs);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    public static string FormatKey(MethodBase method)
    {
        ArgumentNullException.ThrowIfNull(method);
        string declaring = method.DeclaringType is not null
            ? FormatTypeName(method.DeclaringType)
            : "<global>";
        string parameters = string.Join(",", method.GetParameters().Select(p => FormatTypeName(p.ParameterType)));
        return declaring + "::" + method.Name + "(" + parameters + ")";
    }

    public static string FormatShortKey(MethodBase method)
    {
        ArgumentNullException.ThrowIfNull(method);
        string declaring = method.DeclaringType is not null
            ? FormatTypeName(method.DeclaringType)
            : "<global>";
        return declaring + "::" + method.Name;
    }

    private static string FormatTypeName(Type type)
    {
        if (type.IsByRef)
        {
            return FormatTypeName(type.GetElementType()!) + "&";
        }
        if (type.IsPointer)
        {
            return FormatTypeName(type.GetElementType()!) + "*";
        }
        if (type.IsArray)
        {
            int rank = type.GetArrayRank();
            string suffix = rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]";
            return FormatTypeName(type.GetElementType()!) + suffix;
        }
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var def = type.GetGenericTypeDefinition();
            string baseName = (def.FullName ?? def.Name).Replace('+', '/');
            string args = string.Join(",", type.GetGenericArguments().Select(FormatTypeName));
            return baseName + "<" + args + ">";
        }
        return (type.FullName ?? type.Name).Replace('+', '/');
    }

    private void Change(Delegate hook, bool add)
    {
        ArgumentNullException.ThrowIfNull(hook);
        lock (_hooks)
        {
            if (add)
            {
                _hooks.Add(hook);
            }
            else
            {
                int index = _hooks.LastIndexOf(hook);
                if (index >= 0)
                {
                    _hooks.RemoveAt(index);
                }
            }

            Publish();
        }
    }

    private void Publish()
    {
        Delegate? chain = null;
        if (_original is not null && _hooks.Count > 0)
        {
            chain = _original;
            foreach (var hook in _hooks)
            {
                chain = _link!(chain, hook);
            }
        }

        Volatile.Write(ref _current, chain);
        _publish?.Invoke(chain);
    }
}
