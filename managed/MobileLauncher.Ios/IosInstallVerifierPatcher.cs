using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MobileLauncher.Ios;

/// <summary>
/// Adapts the desktop verifier's platform and installation lookup to an imported
/// Windows installation. The release's own hashes and verification methods remain
/// authoritative; this never turns verification into an unconditional success.
/// </summary>
internal static class IosInstallVerifierPatcher
{
    private const string VerifierName = "Terraria.ModLoader.Engine.InstallVerifier";
    private const string DistributionName = "Terraria.ModLoader.Engine.DistributionPlatform";

    internal static int Patch(ModuleDefinition module)
    {
        var verifier = module.GetType(VerifierName);
        if (verifier is null) return 0;

        var cctor = RequireMethod(verifier, ".cctor", "System.Void");
        var detect = RequireMethod(verifier, "DetectPlatform", DistributionName, "System.String&");
        var startup = RequireMethod(verifier, "Startup", "System.Void");
        var check = RequireMethod(verifier, "CheckGoG", "System.Void");
        var checkSteam = RequireMethod(verifier, "CheckSteam", "System.Void");
        var hash = RequireMethod(verifier, "HashMatchesFile", "System.Boolean", "System.String", "System.Byte[]");
        var toBytes = RequireMethod(verifier, "ToByteArray", "System.Byte[]", "System.String", "System.Boolean");
        var vanilla = RequireField(verifier, "VanillaExe", "System.String");
        var versioned = RequireField(verifier, "CheckExe", "System.String");
        var exePath = RequireField(verifier, "vanillaExePath", "System.String");
        var gogHash = RequireField(verifier, "gogHash", "System.Byte[]");
        var steamHash = RequireField(verifier, "steamHash", "System.Byte[]");
        var vanillaSteamApi = RequireField(verifier, "vanillaSteamAPI", "System.String");
        var steamUnsupported = RequireField(verifier, "IsSteamUnsupported", "System.Boolean");
        var distribution = RequireField(verifier, "DistributionPlatform", DistributionName);
        var enumType = module.GetType(DistributionName);
        var offline = enumType?.Fields.SingleOrDefault(f => f.Name == "GoG" && f.IsLiteral);
        if (enumType?.IsEnum != true || offline?.Constant is not int offlineValue ||
            !Calls(startup, detect) || !Calls(startup, check) || !Calls(startup, checkSteam) ||
            !Calls(check, hash) || !Reads(check, gogHash) || !Reads(check, steamHash) ||
            !Reads(check, exePath) || !Reads(startup, distribution) ||
            !check.Body.Instructions.Any(i => IsCall(i, "Terraria.ModLoader.Engine.ErrorReporting", "FatalExit")))
            throw Unsupported("offline verification control flow");

        var instructions = cctor.Body.Instructions.Where(i => i.OpCode != OpCodes.Nop).ToArray();
        string vanillaName = StringAssignment(instructions, vanilla);
        string versionedName = StringAssignment(instructions, versioned);
        var version = verifier.Fields.SingleOrDefault(f => f.Name == "TerrariaVersion" && f.IsLiteral)?.Constant as string;
        if (vanillaName != "Terraria.exe" || !Version.TryParse(version, out _) ||
            versionedName != "Terraria_v" + version + ".exe")
            throw Unsupported("Terraria executable version profile");

        // Only read hashes inside the Windows arm, never the host OS's arm or an
        // arbitrary first hash literal. A changed upstream layout needs review.
        int[] windowsCalls = Enumerable.Range(0, instructions.Length)
            .Where(i => IsCall(instructions[i], "System.Runtime.InteropServices.OSPlatform", "get_Windows")).ToArray();
        if (windowsCalls.Length != 1) throw Unsupported("Windows platform selector");
        int start = windowsCalls[0];
        if (start + 2 >= instructions.Length ||
            !IsCall(instructions[start + 1], "System.Runtime.InteropServices.RuntimeInformation", "IsOSPlatform") ||
            (instructions[start + 2].OpCode.Code != Code.Brfalse && instructions[start + 2].OpCode.Code != Code.Brfalse_S) ||
            instructions[start + 2].Operand is not Instruction otherPlatform)
            throw Unsupported("Windows platform branch");
        int end = Array.IndexOf(instructions, otherPlatform);
        if (end <= start + 3) throw Unsupported("Windows platform branch bounds");
        var windows = instructions[(start + 3)..end];
        string gog = HashAssignment(windows, gogHash, toBytes);
        string steam = HashAssignment(windows, steamHash, toBytes);
        string steamApi = StringAssignment(windows, vanillaSteamApi);
        if (steamApi != "steam_api.dll") throw Unsupported("Windows Steam filename");

        var resolve = module.ImportReference(typeof(IosNoJitBridge).GetMethod(
            nameof(IosNoJitBridge.ResolveImportedTerrariaExecutable))!);

        // The native Steam API paths are irrelevant to the offline verifier and
        // cannot be initialized on iOS. Preserve the release's Windows file data.
        Replace(cctor,
            Instruction.Create(OpCodes.Ldstr, vanillaName), Instruction.Create(OpCodes.Stsfld, vanilla),
            Instruction.Create(OpCodes.Ldstr, versionedName), Instruction.Create(OpCodes.Stsfld, versioned),
            Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Stsfld, steamUnsupported),
            Instruction.Create(OpCodes.Ldstr, steamApi), Instruction.Create(OpCodes.Stsfld, vanillaSteamApi),
            Instruction.Create(OpCodes.Ldstr, gog), Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Call, toBytes), Instruction.Create(OpCodes.Stsfld, gogHash),
            Instruction.Create(OpCodes.Ldstr, steam), Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Call, toBytes), Instruction.Create(OpCodes.Stsfld, steamHash),
            Instruction.Create(OpCodes.Ret));
        Replace(detect,
            Instruction.Create(OpCodes.Ldsfld, versioned), Instruction.Create(OpCodes.Ldsfld, vanilla),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, resolve),
            Instruction.Create(OpCodes.Stsfld, exePath), Instruction.Create(OpCodes.Ldc_I4, offlineValue),
            Instruction.Create(OpCodes.Ret));

        // Startup, CheckGoG, HashMatchesFile, ToByteArray and all other verifier
        // methods are unchanged. CheckGoG checks both release hashes on every launch.
        return 2;
    }

    private static MethodDefinition RequireMethod(TypeDefinition type, string name, string result, params string[] parameters)
    {
        var matches = type.Methods.Where(m => m.Name == name && m.IsStatic && m.HasBody &&
            m.ReturnType.FullName == result && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters)).ToArray();
        if (matches.Length != 1) throw Unsupported(name);
        return matches[0];
    }

    private static FieldDefinition RequireField(TypeDefinition type, string name, string fieldType)
    {
        var matches = type.Fields.Where(f => f.Name == name && f.IsStatic && !f.IsLiteral && f.FieldType.FullName == fieldType).ToArray();
        if (matches.Length != 1) throw Unsupported(name);
        return matches[0];
    }

    private static int AssignmentIndex(Instruction[] instructions, FieldDefinition field)
    {
        var indices = Enumerable.Range(0, instructions.Length).Where(i =>
            instructions[i].OpCode == OpCodes.Stsfld && instructions[i].Operand is FieldReference reference &&
            reference.FullName == field.FullName).ToArray();
        if (indices.Length != 1) throw Unsupported(field.Name + " initializer");
        return indices[0];
    }

    private static string StringAssignment(Instruction[] instructions, FieldDefinition field)
    {
        int index = AssignmentIndex(instructions, field);
        if (index < 1 || instructions[index - 1].OpCode != OpCodes.Ldstr || instructions[index - 1].Operand is not string value)
            throw Unsupported(field.Name + " string initializer");
        return value;
    }

    private static string HashAssignment(Instruction[] instructions, FieldDefinition field, MethodDefinition convert)
    {
        int index = AssignmentIndex(instructions, field);
        if (index < 3 || instructions[index - 1].OpCode != OpCodes.Call ||
            instructions[index - 1].Operand is not MethodReference called || called.FullName != convert.FullName ||
            instructions[index - 2].OpCode != OpCodes.Ldc_I4_1 || instructions[index - 3].OpCode != OpCodes.Ldstr ||
            instructions[index - 3].Operand is not string hex || hex.Length != 32 ||
            hex.Any(c => !char.IsAsciiHexDigit(c)))
            throw Unsupported(field.Name + " Windows hash initializer");
        return hex;
    }

    private static bool Calls(MethodDefinition caller, MethodDefinition target) =>
        caller.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference reference && reference.FullName == target.FullName);

    private static bool Reads(MethodDefinition method, FieldDefinition field) =>
        method.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference reference && reference.FullName == field.FullName);

    private static bool IsCall(Instruction instruction, string type, string method) =>
        instruction.OpCode == OpCodes.Call && instruction.Operand is MethodReference reference &&
        reference.DeclaringType.FullName == type && reference.Name == method;

    private static void Replace(MethodDefinition method, params Instruction[] instructions)
    {
        method.Body = new MethodBody(method);
        foreach (var instruction in instructions) method.Body.Instructions.Add(instruction);
    }

    private static NotSupportedException Unsupported(string detail) => new(
        "The imported tModLoader installation verifier is not supported on iOS (" + detail +
        "). Use the qualified tModLoader release for your Terraria version. Installation verification was not skipped.");
}
