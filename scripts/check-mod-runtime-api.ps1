# check-mod-runtime-api.ps1 -- does the GAME'S OWN runtime have every framework API the mod calls?
#
#   pwsh -NoProfile -File scripts/check-mod-runtime-api.ps1 [-Dll a.dll,b.dll]
#
# The mod is compiled by the host's .NET Framework 2.0 csc against the HOST's mscorlib/System, but it RUNS inside
# TS3W.exe's embedded Mono, whose mscorlib/System/System.Xml (refs/sims3/simcore_02/01/00.dll) are a trimmed 2.0
# profile. An API that exists on the host but not in the game (System.Diagnostics.Stopwatch, say) compiles without a
# word and then takes the interpreter down with a native access violation the first time the method runs
# (0.2.9: entering build mode crashed both games). This reads every TypeRef/MemberRef of the compiled DLL(s) and
# looks each one up in the game's own assemblies.
#
# Exit 0 = every framework reference resolves in the game. Exit 1 = something is missing (listed).
# The member check matches by declaring type (walking base types and interfaces), member name and parameter count.

param(
    [string[]]$Dll,
    [switch]$Quiet
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$Refs = Join-Path $RepoRoot "refs\sims3"
$Release = Join-Path $RepoRoot "SimsOnlineServerHostMod\bin\Release"

# "-File x.ps1 -Dll a.dll,b.dll" arrives as ONE string: split it here.
$Dll = @($Dll | ForEach-Object { $_ -split "," } | Where-Object { $_ })

if (-not $Dll -or $Dll.Count -eq 0) {
    $Dll = @()
    foreach ($name in "SimsOnlineServerHostMod.dll", "SimsOnlinePresentation.dll") {
        $p = Join-Path $Release $name
        if (Test-Path $p) { $Dll += $p }
    }
    $handler = Get-ChildItem $Release -Filter "SimsOnlineHandlers_*.dll" -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($handler) { $Dll += $handler.FullName }
}

if ($Dll.Count -eq 0) {
    Write-Host "check-mod-runtime-api: no DLL to check (build the mod first)." -ForegroundColor Yellow
    exit 0
}

$source = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

public static class GameApiCheck
{
    private sealed class Asm
    {
        public string Name;
        public MetadataReader R;
    }

    private static readonly Dictionary<string, Asm> sAssemblies = new Dictionary<string, Asm>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<string, TypeDefinitionHandle>> sTypes =
        new Dictionary<string, Dictionary<string, TypeDefinitionHandle>>(StringComparer.OrdinalIgnoreCase);
    private static readonly List<PEReader> sKeep = new List<PEReader>();

    public static string LoadGameAssembly(string path)
    {
        PEReader pe = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
        sKeep.Add(pe);
        MetadataReader r = pe.GetMetadataReader();
        Asm a = new Asm();
        a.Name = r.GetString(r.GetAssemblyDefinition().Name);
        a.R = r;
        sAssemblies[a.Name] = a;
        Dictionary<string, TypeDefinitionHandle> map = new Dictionary<string, TypeDefinitionHandle>();
        foreach (TypeDefinitionHandle h in r.TypeDefinitions)
        {
            map[TypeName(r, h)] = h;
        }

        sTypes[a.Name] = map;
        return a.Name + " (" + map.Count + " types)";
    }

    private static string TypeName(MetadataReader r, TypeDefinitionHandle h)
    {
        TypeDefinition t = r.GetTypeDefinition(h);
        string n = r.GetString(t.Name);
        TypeDefinitionHandle decl = t.GetDeclaringType();
        if (!decl.IsNil)
        {
            return TypeName(r, decl) + "+" + n;
        }

        string ns = r.GetString(t.Namespace);
        return ns.Length == 0 ? n : ns + "." + n;
    }

    // Full name of a TypeReference and the assembly it is bound to (nested types go through their declaring reference).
    private static string RefName(MetadataReader r, TypeReferenceHandle h, out string asm)
    {
        TypeReference t = r.GetTypeReference(h);
        string n = r.GetString(t.Name);
        EntityHandle scope = t.ResolutionScope;
        if (scope.Kind == HandleKind.TypeReference)
        {
            return RefName(r, (TypeReferenceHandle)scope, out asm) + "+" + n;
        }

        asm = scope.Kind == HandleKind.AssemblyReference ? r.GetString(r.GetAssemblyReference((AssemblyReferenceHandle)scope).Name) : "?";
        string ns = r.GetString(t.Namespace);
        return ns.Length == 0 ? n : ns + "." + n;
    }

    private static bool Lookup(string asm, string full, out Asm a, out TypeDefinitionHandle th)
    {
        a = null;
        th = default(TypeDefinitionHandle);
        Dictionary<string, TypeDefinitionHandle> map;
        if (asm == null || !sTypes.TryGetValue(asm, out map) || !map.TryGetValue(full, out th))
        {
            return false;
        }

        a = sAssemblies[asm];
        return true;
    }

    private static string Elsewhere(string asm, string full)
    {
        foreach (KeyValuePair<string, Dictionary<string, TypeDefinitionHandle>> kv in sTypes)
        {
            if (!string.Equals(kv.Key, asm, StringComparison.OrdinalIgnoreCase) && kv.Value.ContainsKey(full))
            {
                return " (the game has it in " + kv.Key + " instead)";
            }
        }

        return string.Empty;
    }

    private static int Params(MetadataReader r, BlobHandle sig, out bool method)
    {
        BlobReader br = r.GetBlobReader(sig);
        SignatureHeader hdr = br.ReadSignatureHeader();
        method = hdr.Kind == SignatureKind.Method;
        if (!method)
        {
            return -1;
        }

        if (hdr.IsGeneric)
        {
            br.ReadCompressedInteger();
        }

        return br.ReadCompressedInteger();
    }

    // The declaring type of a TypeSpec (generic instantiation -> its open type, array -> System.Array).
    private static bool SpecType(MetadataReader r, TypeSpecificationHandle h, out EntityHandle type, out bool array, out bool md)
    {
        type = default(EntityHandle);
        array = false;
        md = false;
        BlobReader br = r.GetBlobReader(r.GetTypeSpecification(h).Signature);
        byte b = br.ReadByte();
        if (b == 0x15)
        {
            br.ReadByte();
            type = br.ReadTypeHandle();
            return true;
        }

        if (b == 0x1d)
        {
            array = true;
            return true;
        }

        if (b == 0x14)
        {
            md = true;
            return true;
        }

        return false;
    }

    private static bool Has(Asm a, TypeDefinitionHandle th, string name, bool wantMethod, int paramCount, HashSet<string> seen)
    {
        MetadataReader r = a.R;
        if (!seen.Add(a.Name + "|" + TypeName(r, th)))
        {
            return false;
        }

        TypeDefinition t = r.GetTypeDefinition(th);
        if (wantMethod)
        {
            foreach (MethodDefinitionHandle mh in t.GetMethods())
            {
                MethodDefinition m = r.GetMethodDefinition(mh);
                if (r.GetString(m.Name) != name)
                {
                    continue;
                }

                bool isMethod;
                if (Params(r, m.Signature, out isMethod) == paramCount)
                {
                    return true;
                }
            }
        }
        else
        {
            foreach (FieldDefinitionHandle fh in t.GetFields())
            {
                if (r.GetString(r.GetFieldDefinition(fh).Name) == name)
                {
                    return true;
                }
            }
        }

        if (!t.BaseType.IsNil && Climb(a, t.BaseType, name, wantMethod, paramCount, seen))
        {
            return true;
        }

        foreach (InterfaceImplementationHandle ih in t.GetInterfaceImplementations())
        {
            if (Climb(a, r.GetInterfaceImplementation(ih).Interface, name, wantMethod, paramCount, seen))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Climb(Asm a, EntityHandle h, string name, bool wantMethod, int paramCount, HashSet<string> seen)
    {
        MetadataReader r = a.R;
        if (h.Kind == HandleKind.TypeSpecification)
        {
            EntityHandle inner;
            bool array, md;
            if (!SpecType(r, (TypeSpecificationHandle)h, out inner, out array, out md) || inner.IsNil)
            {
                return false;
            }

            h = inner;
        }

        if (h.Kind == HandleKind.TypeDefinition)
        {
            return Has(a, (TypeDefinitionHandle)h, name, wantMethod, paramCount, seen);
        }

        if (h.Kind == HandleKind.TypeReference)
        {
            string asm;
            string full = RefName(r, (TypeReferenceHandle)h, out asm);
            Asm target;
            TypeDefinitionHandle td;
            if (Lookup(asm, full, out target, out td))
            {
                return Has(target, td, name, wantMethod, paramCount, seen);
            }
        }

        return false;
    }

    public static int TypesChecked, MembersChecked;

    // Self-test hook: does the game's <asm> have <type> with that member (and parameter count)?
    public static bool Probe(string asm, string type, string member, bool method, int paramCount)
    {
        Asm a;
        TypeDefinitionHandle td;
        return Lookup(asm, type, out a, out td) && Has(a, td, member, method, paramCount, new HashSet<string>());
    }

    private static bool IsFramework(string n)
    {
        return n == "mscorlib" || n.StartsWith("System", StringComparison.Ordinal) || n.StartsWith("Microsoft", StringComparison.Ordinal)
            || n == "WindowsBase" || n == "Accessibility" || n == "Mono.Posix" || n == "Mono.Security";
    }

    public static List<string> Check(string dll)
    {
        List<string> problems = new List<string>();
        HashSet<string> said = new HashSet<string>();
        using (PEReader pe = new PEReader(new MemoryStream(File.ReadAllBytes(dll))))
        {
            MetadataReader r = pe.GetMetadataReader();
            foreach (AssemblyReferenceHandle ah in r.AssemblyReferences)
            {
                string n = r.GetString(r.GetAssemblyReference(ah).Name);
                if (!sAssemblies.ContainsKey(n) && IsFramework(n))
                {
                    problems.Add("assembly " + n + " does not exist in the game");
                }
            }

            foreach (TypeReferenceHandle th in r.TypeReferences)
            {
                string asm;
                string full = RefName(r, th, out asm);
                Asm a;
                TypeDefinitionHandle td;
                if (!sAssemblies.ContainsKey(asm))
                {
                    continue;
                }

                TypesChecked++;
                if (!Lookup(asm, full, out a, out td) && said.Add("T|" + asm + "|" + full))
                {
                    problems.Add("type " + full + " [" + asm + "] is missing in the game" + Elsewhere(asm, full));
                }
            }

            foreach (MemberReferenceHandle mh in r.MemberReferences)
            {
                MemberReference m = r.GetMemberReference(mh);
                string name = r.GetString(m.Name);
                EntityHandle parent = m.Parent;
                string asm = null;
                string full = null;
                if (parent.Kind == HandleKind.TypeReference)
                {
                    full = RefName(r, (TypeReferenceHandle)parent, out asm);
                }
                else if (parent.Kind == HandleKind.TypeSpecification)
                {
                    EntityHandle inner;
                    bool array, md;
                    if (!SpecType(r, (TypeSpecificationHandle)parent, out inner, out array, out md) || md)
                    {
                        continue;
                    }

                    if (array)
                    {
                        full = "System.Array";
                        asm = "mscorlib";
                    }
                    else if (inner.Kind == HandleKind.TypeReference)
                    {
                        full = RefName(r, (TypeReferenceHandle)inner, out asm);
                    }
                }

                Asm a;
                TypeDefinitionHandle td;
                if (full == null || !Lookup(asm, full, out a, out td))
                {
                    continue;   // not a game framework type, or the missing type was reported above
                }

                MembersChecked++;
                bool isMethod;
                int pc = Params(r, m.Signature, out isMethod);
                if (!Has(a, td, name, isMethod, pc, new HashSet<string>()))
                {
                    string what ="member " + full + "::" + name + (isMethod ? " (" + pc + " parameters)" : " (field)") + " is missing in the game";
                    if (said.Add(what))
                    {
                        problems.Add(what);
                    }
                }
            }
        }

        return problems;
    }
}
'@

if (-not ("GameApiCheck" -as [type])) {
    # No -ReferencedAssemblies: passing any replaces PowerShell's default reference set (and then List/Dictionary/HashSet
    # are not found); the default set already has System.Reflection.Metadata.
    Add-Type -TypeDefinition $source -Language CSharp
}

foreach ($name in "simcore_00.dll", "simcore_01.dll", "simcore_02.dll") {
    $path = Join-Path $Refs $name
    if (-not (Test-Path $path)) {
        Write-Host "check-mod-runtime-api: missing game reference $path -- cannot check." -ForegroundColor Yellow
        exit 0
    }
    $loaded = [GameApiCheck]::LoadGameAssembly($path)
    if (-not $Quiet) { Write-Host "game runtime: $loaded" }
}

# The checker must not go blind: known-present members must resolve (directly, through a base type, with the right
# parameter count) and known-absent ones must not.
$selfTest = @(
    @("mscorlib", "System.String", "Join", $true, 2, $true),
    @("mscorlib", 'System.Collections.Generic.List`1', "Add", $true, 1, $true),
    @("mscorlib", "System.ArgumentException", "get_Message", $true, 0, $true),
    @("mscorlib", "System.String", "Join", $true, 17, $false),
    @("mscorlib", "System.String", "NoSuchMethodAnywhere", $true, 1, $false),
    @("System", "System.Diagnostics.Stopwatch", "Start", $true, 0, $false)
)
foreach ($t in $selfTest) {
    $got = [GameApiCheck]::Probe($t[0], $t[1], $t[2], $t[3], $t[4])
    if ($got -ne $t[5]) {
        Write-Host ("SELF-TEST FAILED: " + $t[1] + "::" + $t[2] + " (" + $t[4] + ") -> " + $got + ", expected " + $t[5]) -ForegroundColor Red
        exit 2
    }
}

$failed = $false
foreach ($path in $Dll) {
    $full = (Resolve-Path $path).Path
    [GameApiCheck]::TypesChecked = 0
    [GameApiCheck]::MembersChecked = 0
    $problems = [GameApiCheck]::Check($full)
    $scope = "[" + [GameApiCheck]::TypesChecked + " types, " + [GameApiCheck]::MembersChecked + " members checked]"
    if ($problems.Count -eq 0) {
        Write-Host ("OK   " + (Split-Path -Leaf $full) + ": every framework reference exists in the game's runtime " + $scope) -ForegroundColor Green
    }
    else {
        $failed = $true
        Write-Host ("FAIL " + (Split-Path -Leaf $full) + ": " + $problems.Count + " reference(s) the game's runtime does not have") -ForegroundColor Red
        foreach ($p in ($problems | Sort-Object)) { Write-Host "     $p" -ForegroundColor Red }
    }
}

if ($failed) {
    Write-Host "RUNTIME API GATE FAILED -- the game's Mono cannot run these (it crashes natively instead of throwing). Use an API the game has." -ForegroundColor Red
    exit 1
}
exit 0
