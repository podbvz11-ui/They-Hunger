using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using HarmonyLib;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Protects a joining player from a malicious host (security, 2026-12-05). The game's save format names the .NET type
    /// of every object it stores, and the reader creates whatever type it is told, so a crafted save could make the
    /// joiner's game create arbitrary types (a classic deserialization attack). Since the lobby browser lists public
    /// Steam lobbies, a stranger can be the host. While <see cref="Enforced"/> (a client loading the save the host sent,
    /// also on a resync or rejoin), only the game's own types, primitives and a short list of safe framework types are
    /// allowed. Any other type is refused (the reader skips that property: its catch per property swallows our
    /// exception, so the dangerous object is never created), and Session leaves the game once the level shows. Local saves are never blocked: a type outside the list is only logged
    /// once, so the list can be checked against real saves.
    ///
    /// Adapted from TABMP (https://github.com/Tanaille/TABMultiplayer, TABMP.Net/SaveFilter.cs, MIT, Copyright (c) 2026
    /// Tanaille; see THIRD-PARTY-NOTICES.md): the hook on DXVision's TypeNameConverter.ConvertToType and the allow-list.
    /// Ours decides "enforced" from the session state and has an ini switch (SaveTypeFilter, on by default).
    /// </summary>
    [HarmonyPatch]
    internal static class SaveFilter
    {
        /// <summary>ini SaveTypeFilter (default true). Off: host saves are only logged, like local ones.</summary>
        public static bool Wanted = true;

        /// <summary>Types blocked in host saves since the start of this process.</summary>
        public static int Blocked;

        private static readonly HashSet<string> Logged = new HashSet<string>();

        private static readonly HashSet<string> GameAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "TheyAreBillions", "DXVision", "DXPlatform_Desktop" };

        private static readonly HashSet<string> SafeNamespaces = new HashSet<string>
            { "System.Collections.Generic", "System.Collections.ObjectModel", "System.Collections" };

        private static readonly HashSet<Type> SafeTypes = new HashSet<Type>
        {
            typeof(string), typeof(decimal), typeof(DateTime), typeof(TimeSpan), typeof(Guid), typeof(DateTimeOffset),
            typeof(Version), typeof(object),
            typeof(Point), typeof(PointF), typeof(Size), typeof(SizeF), typeof(Rectangle), typeof(RectangleF), typeof(Color),
            // Real saves hold Bitmap and Bitmap[] (seen in alphabeta12, 2026-12-06). DXVision's BinaryReaderTools reads a Bitmap as
            // image bytes through Image.FromStream, never by creating an arbitrary type, so it is safe to allow.
            typeof(Bitmap),
        };

        /// <summary>mscorlib, System and System.Core (HashSet lives there in .NET Framework): the only homes of the collection types.</summary>
        private static readonly HashSet<Assembly> FrameworkAssemblies = new HashSet<Assembly>
            { typeof(object).Assembly, typeof(Uri).Assembly, typeof(HashSet<int>).Assembly };

        private static readonly HashSet<string> SafeGenerics = new HashSet<string>
            { "System.Nullable`1", "System.Collections.Generic.KeyValuePair`2" };

        /// <summary>
        /// True while the save being read came from the network: this PC is a client in a session game (the host's own
        /// save and replays are local). A client never loads a save of its own during a session.
        /// </summary>
        public static bool Enforced => Wanted && !Session.IsHost && Session.Current >= Session.Phase.Starting && !Replay.Playing;

        private static MethodBase Target() =>
            typeof(DXVision.DXScene).Assembly.GetType("DXVision.Serialization.Advanced.TypeNameConverter")
                ?.GetMethod("ConvertToType", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(string) }, null);

        [HarmonyPrepare]
        private static bool Prepare()
        {
            if (Target() != null) return true;
            Log.Error("SaveFilter: the save reader's type lookup (TypeNameConverter.ConvertToType) was not found: host saves are NOT filtered");
            return false;
        }

        [HarmonyTargetMethod]
        private static MethodBase TargetMethod() => Target();

        /// <summary>Checks every type the save reader resolves; a disallowed one throws (host save) or is logged once (local save).</summary>
        [HarmonyPostfix]
        private static void Postfix(string typeName, Type __result)
        {
            if (__result == null || Allowed(__result)) return;
            bool enforced = Enforced;
            bool first;
            lock (Logged) first = Logged.Add((enforced ? "net:" : "local:") + (__result.AssemblyQualifiedName ?? typeName));
            if (enforced)
            {
                Blocked++;
                if (first) Log.Error("SaveFilter: BLOCKED the type " + __result.FullName + " (" + __result.Assembly.GetName().Name + ") in the host's save: that data is skipped and this client leaves the game");
                throw new InvalidOperationException("They Hunger: the host's save names a type that is not allowed: " + __result.FullName);
            }
            if (first)
                Log.Info("SaveFilter: a local save uses " + __result.FullName + " (" + __result.Assembly.GetName().Name + "): allowed here, would be blocked in a host's save");
        }

        /// <summary>
        /// Allowed: primitives, enums, the listed safe types, anything from the game's own assemblies, and generic collections,
        /// nullables and tuples from the framework, each only if its generic arguments are allowed too.
        /// </summary>
        public static bool Allowed(Type t)
        {
            if (t == null) return true;
            if (t.IsArray || t.IsByRef || t.IsPointer) return Allowed(t.GetElementType());
            if (t.IsPrimitive || t.IsEnum || SafeTypes.Contains(t)) return true;
            if (GameAssemblies.Contains(t.Assembly.GetName().Name)) return GenericArgsAllowed(t);
            if (t.IsGenericType)
            {
                Type def = t.GetGenericTypeDefinition();
                string name = def.FullName ?? "";
                if (FrameworkAssemblies.Contains(def.Assembly) && (SafeGenerics.Contains(name) || (def.Namespace != null && SafeNamespaces.Contains(def.Namespace))
                                  || name.StartsWith("System.Tuple`", StringComparison.Ordinal) || name.StartsWith("System.ValueTuple`", StringComparison.Ordinal)))
                    return GenericArgsAllowed(t);
                return false;
            }
            if (t.Namespace != null && SafeNamespaces.Contains(t.Namespace))
                return FrameworkAssemblies.Contains(t.Assembly);
            return false;
        }

        private static bool GenericArgsAllowed(Type t)
        {
            if (!t.IsGenericType) return true;
            foreach (Type arg in t.GetGenericArguments())
                if (!Allowed(arg)) return false;
            return true;
        }
    }
}
