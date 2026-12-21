using MMCA.Common.Testing.Architecture.Metadata;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// The cryptographic primitives only allowlisted types may name, as type full names: the RSA,
    /// ECDSA, ECDH and DSA key types, the HMAC family, the AES family and the authenticated ciphers,
    /// the key derivation functions (PBKDF2 as <c>Rfc2898DeriveBytes</c>, and <c>HKDF</c>), the KMAC
    /// family, the post-quantum key types (ML-KEM, ML-DSA, SLH-DSA and Composite ML-DSA), and the
    /// certificate extension classes that hand out a certificate's key. Matching is on whole name
    /// segments, so each platform subclass (<c>Cng</c>, <c>OpenSsl</c>) and each KMAC XOF variant is
    /// listed by its own name. <c>RandomNumberGenerator</c> and the SHA-2 and SHA-3 hash types are
    /// deliberately absent: they hold no key. <c>IncrementalHash</c> and <c>CryptographicOperations</c>
    /// are absent as types, because most of their members hold no key either (<c>CreateHash</c>,
    /// <c>VerifyCurrentHash</c>, <c>VerifyHashAndReset</c>, <c>FixedTimeEquals</c>); their keyed hashing
    /// members (<c>IncrementalHash.CreateHMAC</c> and the <c>CryptographicOperations</c> HMAC one-shots)
    /// take an HMAC key exactly as <c>HMACSHA256</c> does, so the rule restricts those by member instead
    /// (see <see cref="KeyedHashingMembers"/>).
    /// </summary>
    public static readonly IReadOnlyList<string> RestrictedCryptographyPrimitives =
    [
        "System.Security.Cryptography.RSA",
        "System.Security.Cryptography.RSACng",
        "System.Security.Cryptography.RSACryptoServiceProvider",
        "System.Security.Cryptography.RSAOpenSsl",
        "System.Security.Cryptography.ECDsa",
        "System.Security.Cryptography.ECDsaCng",
        "System.Security.Cryptography.ECDsaOpenSsl",
        "System.Security.Cryptography.ECDiffieHellman",
        "System.Security.Cryptography.ECDiffieHellmanCng",
        "System.Security.Cryptography.ECDiffieHellmanOpenSsl",
        "System.Security.Cryptography.DSA",
        "System.Security.Cryptography.DSACng",
        "System.Security.Cryptography.DSACryptoServiceProvider",
        "System.Security.Cryptography.DSAOpenSsl",
        "System.Security.Cryptography.HMAC",
        "System.Security.Cryptography.HMACMD5",
        "System.Security.Cryptography.HMACSHA1",
        "System.Security.Cryptography.HMACSHA256",
        "System.Security.Cryptography.HMACSHA384",
        "System.Security.Cryptography.HMACSHA512",
        "System.Security.Cryptography.HMACSHA3_256",
        "System.Security.Cryptography.HMACSHA3_384",
        "System.Security.Cryptography.HMACSHA3_512",
        "System.Security.Cryptography.Aes",
        "System.Security.Cryptography.AesCng",
        "System.Security.Cryptography.AesCryptoServiceProvider",
        "System.Security.Cryptography.AesManaged",
        "System.Security.Cryptography.AesGcm",
        "System.Security.Cryptography.AesCcm",
        "System.Security.Cryptography.ChaCha20Poly1305",
        "System.Security.Cryptography.Rfc2898DeriveBytes",
        "System.Security.Cryptography.HKDF",
        "System.Security.Cryptography.Kmac128",
        "System.Security.Cryptography.Kmac256",
        "System.Security.Cryptography.KmacXof128",
        "System.Security.Cryptography.KmacXof256",
        "System.Security.Cryptography.MLKem",
        "System.Security.Cryptography.MLKemCng",
        "System.Security.Cryptography.MLKemOpenSsl",
        "System.Security.Cryptography.MLDsa",
        "System.Security.Cryptography.MLDsaCng",
        "System.Security.Cryptography.MLDsaOpenSsl",
        "System.Security.Cryptography.SlhDsa",
        "System.Security.Cryptography.SlhDsaCng",
        "System.Security.Cryptography.SlhDsaOpenSsl",
        "System.Security.Cryptography.CompositeMLDsa",
        "System.Security.Cryptography.CompositeMLDsaCng",
        "System.Security.Cryptography.X509Certificates.RSACertificateExtensions",
        "System.Security.Cryptography.X509Certificates.ECDsaCertificateExtensions",
        "System.Security.Cryptography.X509Certificates.DSACertificateExtensions",
    ];

    private const string X509Certificate2Type = "System.Security.Cryptography.X509Certificates.X509Certificate2";

    /// <summary>
    /// The <c>X509Certificate2</c> members that read, attach or load a private key. <c>CreateFromPem</c>
    /// counts only in its two-argument (certificate plus key) form.
    /// </summary>
    private static readonly string[] X509PrivateKeyMembers =
    [
        "get_PrivateKey",
        "set_PrivateKey",
        "CopyWithPrivateKey",
        "GetECDiffieHellmanPrivateKey",
        "GetMLDsaPrivateKey",
        "GetMLKemPrivateKey",
        "GetSlhDsaPrivateKey",
        "GetCompositeMLDsaPrivateKey",
        "CreateFromPem",
        "CreateFromPemFile",
        "CreateFromEncryptedPem",
        "CreateFromEncryptedPemFile",
    ];

    /// <summary>
    /// The keyed hashing members of the two otherwise keyless hash types, as declaring type full name
    /// and member name: each takes an HMAC key, so a call holds a key exactly as <c>HMACSHA256</c> does.
    /// Every other member of the two types stays free. Named by string so one table serves net10.0 and
    /// net11.0 (<c>VerifyHmac</c> and <c>VerifyHmacAsync</c> exist from net11.0 on); every overload of
    /// a listed name counts.
    /// </summary>
    private static readonly (string DeclaringType, string Member)[] KeyedHashingMembers =
    [
        ("System.Security.Cryptography.IncrementalHash", "CreateHMAC"),
        ("System.Security.Cryptography.CryptographicOperations", "HmacData"),
        ("System.Security.Cryptography.CryptographicOperations", "HmacDataAsync"),
        ("System.Security.Cryptography.CryptographicOperations", "TryHmacData"),
        ("System.Security.Cryptography.CryptographicOperations", "VerifyHmac"),
        ("System.Security.Cryptography.CryptographicOperations", "VerifyHmacAsync"),
    ];

    /// <summary>
    /// Key-holding cryptography stays in a reviewed set of types: no type outside
    /// <paramref name="allowedTypes"/> may reference a <see cref="RestrictedCryptographyPrimitives"/>
    /// type, an <c>X509Certificate2</c> private-key member or a keyed hashing member of
    /// <c>IncrementalHash</c> or <c>CryptographicOperations</c>. A new place that signs, encrypts,
    /// computes a keyed hash, derives a key or handles a certificate's private key then fails the build
    /// until someone reviews it and
    /// adds it to the allowlist, so the inventory of key uses (what to re-check when an algorithm or a
    /// key size has to change) stays complete.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Scope.</b> A map that declares business modules is scanned over its module layers only: the
    /// framework (<c>MMCA.Common</c>) layers are skipped, because MMCA.Common's own subclass already
    /// inventories the framework's key uses, so a consumer lists only its own types and never restates
    /// framework internals. A map with no modules (MMCA.Common itself) is scanned over every layer.
    /// </para>
    /// <para>
    /// Each scanned assembly is read with the <see cref="ArchitectureTypes"/> engine (so its
    /// exclusions apply: compiler-generated code counts toward the type that wrote it, and types
    /// declared in <c>System</c> or <c>Microsoft</c> namespaces are skipped). Each violation names the
    /// type and the primitive (a member as <c>Type.Member</c>, such as
    /// <c>IncrementalHash.CreateHMAC</c>). An allowlist entry is a type full name in reflection spelling
    /// (<c>Namespace.Outer+Inner</c>); an entry also covers the types nested in it.
    /// </para>
    /// <para>
    /// <b>Stale entries.</b> An entry that names no scanned type (neither the type itself nor a type
    /// nested in it) fails too, so a renamed or deleted type cannot leave a dead entry that silently
    /// pre-approves a later type reusing the name.
    /// </para>
    /// </remarks>
    /// <param name="map">The repo's architecture map.</param>
    /// <param name="allowedTypes">The type full names permitted to use the restricted primitives.</param>
    public static void CryptographyStaysInAllowlistedTypes(
        IArchitectureMap map,
        IReadOnlyCollection<string> allowedTypes)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(allowedTypes);

        var assemblies = CryptographyScanAssemblies(map);

        assemblies.Should().NotBeEmpty(
            because: "the cryptography-usage rule found no assemblies in the map, so it would verify nothing");

        var violations = new List<string>();
        var scannedTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assembly in assemblies)
        {
            var handWritten = ArchitectureTypes.InAssembly(assembly);
            var inScope = handWritten.GetTypeNames().ToHashSet(StringComparer.Ordinal);
            scannedTypes.UnionWith(inScope);
            violations.AddRange(CryptographyUsesIn(assembly, handWritten, inScope, allowedTypes));
        }

        violations.AddRange(StaleCryptographyEntries(allowedTypes, scannedTypes));

        ArchitectureAssert.NoViolations(
            violations.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            "Key-holding cryptography (RSA, ECDSA, ECDH, DSA, HMAC (keyed hashing through IncrementalHash or "
                + "CryptographicOperations included), KMAC, AES, AES-GCM, ChaCha20-Poly1305, "
                + "PBKDF2, HKDF, ML-KEM, ML-DSA, SLH-DSA, certificate private keys) stays in the reviewed "
                + "types of the allowlist, so every key use is inventoried. Route the work through an "
                + "existing allowlisted type, or review the new use and add the type to the allowlist; "
                + "remove an entry that names no scanned type");
    }

    /// <summary>
    /// The assemblies the cryptography rule reads: the module layers when the map declares modules
    /// (framework layers carry an empty module name), otherwise every layer, de-duplicated and on disk.
    /// </summary>
    private static List<Assembly> CryptographyScanAssemblies(IArchitectureMap map)
    {
        var declaresModules = map.ModuleNames.Count > 0;
        return [.. map.Layers
            .Where(layer => !declaresModules || layer.Module.Length > 0)
            .Select(layer => layer.Assembly)
            .Where(assembly => !string.IsNullOrEmpty(assembly.Location) && File.Exists(assembly.Location))
            .Distinct()];
    }

    /// <summary>The allowlist entries that name no scanned type, nested types included, one line each.</summary>
    private static IEnumerable<string> StaleCryptographyEntries(
        IReadOnlyCollection<string> allowedTypes,
        HashSet<string> scannedTypes) =>
        allowedTypes
            .Where(entry => !scannedTypes.Contains(entry)
                && !scannedTypes.Any(name => name.StartsWith(entry + "+", StringComparison.Ordinal)))
            .Select(entry => $"  - allowlist entry {entry} names no scanned type (stale: remove it)");

    /// <summary>The restricted uses in one assembly outside the allowlist, one line per type and primitive.</summary>
    private static IEnumerable<string> CryptographyUsesIn(
        Assembly assembly,
        ArchitectureTypes handWritten,
        HashSet<string> inScope,
        IReadOnlyCollection<string> allowedTypes)
    {
        var candidates = handWritten
            .ShouldNot()
            .HaveDependencyOnAny([.. RestrictedCryptographyPrimitives])
            .FailingTypeNames
            .Where(name => !IsAllowedCryptographyUser(name, allowedTypes))
            .ToHashSet(StringComparer.Ordinal);

        var module = MetadataModule.Load(assembly.Location);

        foreach (var type in module.Types)
        {
            if (candidates.Contains(type.ReflectionFullName))
            {
                foreach (var primitive in PrimitivesNamedBy(type))
                {
                    yield return $"  - {type.ReflectionFullName} references {primitive}";
                }
            }

            var owner = CryptographyOwner(type);
            if (!inScope.Contains(owner.ReflectionFullName) || IsAllowedCryptographyUser(owner.ReflectionFullName, allowedTypes))
            {
                continue;
            }

            foreach (var member in RestrictedMembersCalledBy(type))
            {
                yield return $"  - {owner.ReflectionFullName} references {member}";
            }
        }
    }

    /// <summary>The restricted primitives one type depends on, each checked on its own so the report names it.</summary>
    private static IEnumerable<string> PrimitivesNamedBy(MetadataType type) =>
        RestrictedCryptographyPrimitives.Where(primitive =>
            TypeDependencyScan.DependsOnAny(type, new DependencyNameTree([primitive])));

    /// <summary>
    /// The restricted members one type's own method bodies call, each as <c>Type.Member</c>: the
    /// <c>X509Certificate2</c> private-key members and the keyed hashing members.
    /// </summary>
    private static IEnumerable<string> RestrictedMembersCalledBy(MetadataType type) =>
        type.Methods
            .Where(method => method.HasBody)
            .SelectMany(method => method.Instructions)
            .Select(instruction => instruction.Operand)
            .OfType<MethodOperand>()
            .Where(callee => IsX509PrivateKeyMember(callee) || IsKeyedHashingMember(callee))
            .Select(callee => $"{callee.DeclaringType.ElementType.Name}.{MemberName(callee.Name)}");

    /// <summary>Whether a callee is an <c>X509Certificate2</c> member that reads, attaches or loads a private key.</summary>
    private static bool IsX509PrivateKeyMember(MethodOperand callee) =>
        string.Equals(callee.DeclaringType.FullName, X509Certificate2Type, StringComparison.Ordinal)
        && X509PrivateKeyMembers.Contains(callee.Name, StringComparer.Ordinal)
        && (!string.Equals(callee.Name, "CreateFromPem", StringComparison.Ordinal) || callee.ParameterTypes.Length >= 2);

    /// <summary>Whether a callee is one of the <see cref="KeyedHashingMembers"/>, any overload.</summary>
    private static bool IsKeyedHashingMember(MethodOperand callee) =>
        Array.Exists(KeyedHashingMembers, member =>
            string.Equals(callee.DeclaringType.FullName, member.DeclaringType, StringComparison.Ordinal)
            && string.Equals(callee.Name, member.Member, StringComparison.Ordinal));

    /// <summary>A member name as the report spells it: a property accessor reads as the property.</summary>
    private static string MemberName(string methodName) =>
        methodName.StartsWith("get_", StringComparison.Ordinal) || methodName.StartsWith("set_", StringComparison.Ordinal)
            ? methodName[4..]
            : methodName;

    /// <summary>The hand-written type a compiler-generated type (lambda closure, state machine) belongs to.</summary>
    private static MetadataType CryptographyOwner(MetadataType type)
    {
        var owner = type;
        while (owner.IsCompilerGenerated && owner.DeclaringType is not null)
        {
            owner = owner.DeclaringType;
        }

        return owner;
    }

    /// <summary>Whether a type (reflection spelling) is an allowlist entry or nested inside one.</summary>
    private static bool IsAllowedCryptographyUser(string typeFullName, IReadOnlyCollection<string> allowedTypes) =>
        allowedTypes.Any(entry =>
            string.Equals(typeFullName, entry, StringComparison.Ordinal)
            || typeFullName.StartsWith(entry + "+", StringComparison.Ordinal));
}
