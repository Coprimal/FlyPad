using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

const string KeyVariable = "FLYPAD_LINUX_UPDATE_KEY";
const string Usage = $"""
    usage: FeedSigner keygen --pub-out <file>   new key pair: the seed (base64) goes to stdout, nothing else does;
                                                the public key (base64) goes to <file>, which must not exist
           FeedSigner sign <file>               write <file>.sig: the base64 Ed25519 signature of the file's bytes,
                                                made with the seed (base64) in {KeyVariable}
           FeedSigner --help
    """;

// No message may contain the key: I/O errors print their message (a path), any other exception only its type.
try
{
    switch (args)
    {
        case ["keygen", "--pub-out", var pubFile]:
            KeyGen(pubFile);
            return 0;
        case ["sign", var file]:
            return Sign(file);
        case ["--help"]:
            Console.Error.WriteLine(Usage);
            return 0;
        default:
            Console.Error.WriteLine(Usage);
            return 2;
    }
}
catch (Exception ex)
{
    return Fail(ex is IOException or UnauthorizedAccessException ? ex.Message : ex.GetType().Name);
}

static void KeyGen(string pubFile)
{
    var seed = RandomNumberGenerator.GetBytes(Ed25519PrivateKeyParameters.KeySize);
    var publicKey = new Ed25519PrivateKeyParameters(seed).GeneratePublicKey().GetEncoded();
    // The public key first: when it can't be written, stdout stays empty.
    using (var writer = new StreamWriter(new FileStream(pubFile, FileMode.CreateNew)))
        writer.Write(Convert.ToBase64String(publicKey) + "\n");
    Console.Out.Write(Convert.ToBase64String(seed) + "\n");
}

static int Sign(string file)
{
    var key = Environment.GetEnvironmentVariable(KeyVariable)?.Trim();
    if (string.IsNullOrEmpty(key)) return Fail($"{KeyVariable} is not set");
    var seed = new byte[Ed25519PrivateKeyParameters.KeySize];
    // False too when the key decodes to more than 32 bytes.
    if (!Convert.TryFromBase64String(key, seed, out var length) || length != seed.Length)
        return Fail($"{KeyVariable} is not the base64 of a {seed.Length}-byte seed");

    var data = File.ReadAllBytes(file);
    var privateKey = new Ed25519PrivateKeyParameters(seed);
    var signer = new Ed25519Signer();
    signer.Init(forSigning: true, privateKey);
    signer.BlockUpdate(data, 0, data.Length);
    var signature = signer.GenerateSignature();

    var verifier = new Ed25519Signer();
    verifier.Init(forSigning: false, privateKey.GeneratePublicKey());
    verifier.BlockUpdate(data, 0, data.Length);
    if (!verifier.VerifySignature(signature)) return Fail("the new signature does not verify");
    File.WriteAllText(file + ".sig", Convert.ToBase64String(signature) + "\n");
    return 0;
}

static int Fail(string message)
{
    Console.Error.WriteLine($"FeedSigner: {message}");
    return 1;
}
