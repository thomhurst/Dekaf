using System.Buffers;
using System.Buffers.Text;
using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dekaf.Security.Sasl;

internal static class OAuthBearerJwtAssertion
{
    private static readonly HashSet<string> s_reservedClaims = new(StringComparer.Ordinal)
    {
        "iss",
        "sub",
        "aud",
        "exp",
        "nbf",
        "iat",
        "jti"
    };

    internal static string Create(OAuthBearerConfig config, DateTimeOffset now)
    {
        OAuthBearerJwtBearerOptions options = config.JwtBearer
            ?? throw new InvalidOperationException("JWT-bearer OAuth config requires JwtBearer options");

        return Create(
            config.ClientId,
            options.PrivateKey,
            options.Audience,
            options.Issuer,
            options.Subject,
            options.KeyId,
            options.AdditionalClaims,
            options.AssertionLifetime,
            options.SigningAlgorithm,
            now);
    }

    internal static string Create(
        string clientId,
        OAuthBearerClientAssertionOptions options,
        DateTimeOffset now)
    {
        return Create(
        clientId,
        options.PrivateKey,
        options.Audience,
        options.Issuer,
        options.Subject,
        options.KeyId,
        options.AdditionalClaims,
        options.AssertionLifetime,
        options.SigningAlgorithm,
        now);
    }

    private static string Create(
        string clientIdValue,
        AsymmetricAlgorithm? privateKeyValue,
        string? audienceValue,
        string? issuerValue,
        string? subjectValue,
        string? keyId,
        IReadOnlyDictionary<string, object?>? additionalClaims,
        TimeSpan assertionLifetime,
        OAuthBearerJwtSigningAlgorithm? signingAlgorithm,
        DateTimeOffset now)
    {
        string clientId = Required(clientIdValue, "OAuth client ID is required");
        string audience = Required(audienceValue, "JWT-bearer OAuth audience is required");
        string issuer = string.IsNullOrWhiteSpace(issuerValue) ? clientId : issuerValue!;
        string subject = string.IsNullOrWhiteSpace(subjectValue) ? clientId : subjectValue!;
        AsymmetricAlgorithm privateKey = privateKeyValue
            ?? throw new InvalidOperationException("JWT-bearer OAuth private key is required");
        if (assertionLifetime <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("JWT-bearer assertion lifetime must be positive");
        }

        ValidateAdditionalClaims(additionalClaims);

        OAuthBearerJwtSigningAlgorithm algorithm = ResolveAlgorithm(privateKey, signingAlgorithm);
        string header = Base64UrlJson(writer =>
        {
            writer.WriteString("alg", AlgorithmName(algorithm));
            writer.WriteString("typ", "JWT");
            if (!string.IsNullOrWhiteSpace(keyId))
            {
                writer.WriteString("kid", keyId);
            }
        });

        DateTimeOffset expiresAt = now.Add(assertionLifetime);
        string payload = Base64UrlJson(writer =>
        {
            writer.WriteString("iss", issuer);
            writer.WriteString("sub", subject);
            writer.WriteString("aud", audience);
            writer.WriteNumber("iat", now.ToUnixTimeSeconds());
            writer.WriteNumber("exp", expiresAt.ToUnixTimeSeconds());
            writer.WriteString("jti", Guid.NewGuid().ToString("N"));

            if (additionalClaims is not null)
            {
                foreach ((string? name, object? value) in additionalClaims)
                {
                    WriteAdditionalClaim(writer, name, value);
                }
            }
        });

        string signingInput = $"{header}.{payload}";
        byte[] signature = Sign(privateKey, algorithm, Encoding.ASCII.GetBytes(signingInput));
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    private static string Required(string? value, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(message);
        }

        return value!;
    }

    private static void ValidateAdditionalClaims(IReadOnlyDictionary<string, object?>? claims)
    {
        if (claims is null)
        {
            return;
        }

        foreach (string name in claims.Keys)
        {
            if (s_reservedClaims.Contains(name))
            {
                throw new InvalidOperationException($"JWT-bearer additional claim '{name}' conflicts with a reserved assertion claim");
            }
        }
    }

    private static void WriteAdditionalClaim(Utf8JsonWriter writer, string name, object? value)
    {
        writer.WritePropertyName(name);
        WriteAdditionalClaimValue(writer, name, value);
    }

    private static void WriteAdditionalClaimValue(Utf8JsonWriter writer, string claimName, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string stringValue:
                writer.WriteStringValue(stringValue);
                break;
            case bool boolValue:
                writer.WriteBooleanValue(boolValue);
                break;
            case byte byteValue:
                writer.WriteNumberValue(byteValue);
                break;
            case sbyte sbyteValue:
                writer.WriteNumberValue(sbyteValue);
                break;
            case short shortValue:
                writer.WriteNumberValue(shortValue);
                break;
            case ushort ushortValue:
                writer.WriteNumberValue(ushortValue);
                break;
            case int intValue:
                writer.WriteNumberValue(intValue);
                break;
            case uint uintValue:
                writer.WriteNumberValue(uintValue);
                break;
            case long longValue:
                writer.WriteNumberValue(longValue);
                break;
            case ulong ulongValue:
                writer.WriteNumberValue(ulongValue);
                break;
            case float floatValue:
                WriteAdditionalClaimNumberValue(writer, claimName, floatValue);
                break;
            case double doubleValue:
                WriteAdditionalClaimNumberValue(writer, claimName, doubleValue);
                break;
            case decimal decimalValue:
                writer.WriteNumberValue(decimalValue);
                break;
            case DateTime dateTimeValue:
                writer.WriteStringValue(dateTimeValue);
                break;
            case DateTimeOffset dateTimeOffsetValue:
                writer.WriteStringValue(dateTimeOffsetValue);
                break;
            case Guid guidValue:
                writer.WriteStringValue(guidValue);
                break;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                break;
            case JsonElement jsonElement:
                jsonElement.WriteTo(writer);
                break;
            case JsonDocument jsonDocument:
                jsonDocument.RootElement.WriteTo(writer);
                break;
            case IReadOnlyDictionary<string, object?> objectDictionary:
                WriteAdditionalClaimObject(writer, claimName, objectDictionary);
                break;
            case IEnumerable enumerable:
                writer.WriteStartArray();
                foreach (object item in enumerable)
                {
                    WriteAdditionalClaimValue(writer, claimName, item);
                }

                writer.WriteEndArray();
                break;
            default:
                throw UnsupportedAdditionalClaimValue(claimName, value);
        }
    }

    private static void WriteAdditionalClaimNumberValue(Utf8JsonWriter writer, string claimName, float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            throw UnsupportedAdditionalClaimValue(claimName, value);
        }

        writer.WriteNumberValue(value);
    }

    private static void WriteAdditionalClaimNumberValue(Utf8JsonWriter writer, string claimName, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw UnsupportedAdditionalClaimValue(claimName, value);
        }

        writer.WriteNumberValue(value);
    }

    private static InvalidOperationException UnsupportedAdditionalClaimValue(string claimName, object value)
    {
        return new InvalidOperationException(
            $"JWT-bearer additional claim '{claimName}' has unsupported value type '{value.GetType().FullName}'. " +
            "Use primitive values, JsonElement, byte arrays, arrays, or dictionaries.");
    }

    private static void WriteAdditionalClaimObject(
        Utf8JsonWriter writer,
        string claimName,
        IReadOnlyDictionary<string, object?> value)
    {
        writer.WriteStartObject();
        foreach ((string? propertyName, object? propertyValue) in value)
        {
            writer.WritePropertyName(propertyName);
            WriteAdditionalClaimValue(writer, claimName, propertyValue);
        }

        writer.WriteEndObject();
    }

    private static string Base64UrlJson(Action<Utf8JsonWriter> writeProperties)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.WrittenSpan);
    }

    private static OAuthBearerJwtSigningAlgorithm ResolveAlgorithm(
        AsymmetricAlgorithm key,
        OAuthBearerJwtSigningAlgorithm? configured)
    {
        if (configured is not null)
        {
            return configured.Value;
        }

        return key switch
        {
            RSA => OAuthBearerJwtSigningAlgorithm.Rs256,
            ECDsa ecdsa when ecdsa.KeySize <= 256 => OAuthBearerJwtSigningAlgorithm.Es256,
            ECDsa ecdsa when ecdsa.KeySize <= 384 => OAuthBearerJwtSigningAlgorithm.Es384,
            ECDsa => OAuthBearerJwtSigningAlgorithm.Es512,
            _ => throw new InvalidOperationException("JWT-bearer OAuth private key must be RSA or ECDSA")
        };
    }

    private static string AlgorithmName(OAuthBearerJwtSigningAlgorithm algorithm)
    {
        return algorithm switch
        {
            OAuthBearerJwtSigningAlgorithm.Rs256 => "RS256",
            OAuthBearerJwtSigningAlgorithm.Rs384 => "RS384",
            OAuthBearerJwtSigningAlgorithm.Rs512 => "RS512",
            OAuthBearerJwtSigningAlgorithm.Ps256 => "PS256",
            OAuthBearerJwtSigningAlgorithm.Ps384 => "PS384",
            OAuthBearerJwtSigningAlgorithm.Ps512 => "PS512",
            OAuthBearerJwtSigningAlgorithm.Es256 => "ES256",
            OAuthBearerJwtSigningAlgorithm.Es384 => "ES384",
            OAuthBearerJwtSigningAlgorithm.Es512 => "ES512",
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, null)
        };
    }

    private static byte[] Sign(
        AsymmetricAlgorithm key,
        OAuthBearerJwtSigningAlgorithm algorithm,
        byte[] signingInput)
    {
        return algorithm switch
        {
            OAuthBearerJwtSigningAlgorithm.Rs256 => SignRsa(key, signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            OAuthBearerJwtSigningAlgorithm.Rs384 => SignRsa(key, signingInput, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1),
            OAuthBearerJwtSigningAlgorithm.Rs512 => SignRsa(key, signingInput, HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1),
            OAuthBearerJwtSigningAlgorithm.Ps256 => SignRsa(key, signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pss),
            OAuthBearerJwtSigningAlgorithm.Ps384 => SignRsa(key, signingInput, HashAlgorithmName.SHA384, RSASignaturePadding.Pss),
            OAuthBearerJwtSigningAlgorithm.Ps512 => SignRsa(key, signingInput, HashAlgorithmName.SHA512, RSASignaturePadding.Pss),
            OAuthBearerJwtSigningAlgorithm.Es256 => SignEcdsa(key, signingInput, HashAlgorithmName.SHA256),
            OAuthBearerJwtSigningAlgorithm.Es384 => SignEcdsa(key, signingInput, HashAlgorithmName.SHA384),
            OAuthBearerJwtSigningAlgorithm.Es512 => SignEcdsa(key, signingInput, HashAlgorithmName.SHA512),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, null)
        };
    }

    private static byte[] SignRsa(
        AsymmetricAlgorithm key,
        byte[] signingInput,
        HashAlgorithmName hashAlgorithm,
        RSASignaturePadding padding)
    {
        if (key is not RSA rsa)
        {
            throw new InvalidOperationException("Selected JWT-bearer signing algorithm requires an RSA private key");
        }

        return rsa.SignData(signingInput, hashAlgorithm, padding);
    }

    private static byte[] SignEcdsa(
        AsymmetricAlgorithm key,
        byte[] signingInput,
        HashAlgorithmName hashAlgorithm)
    {
        if (key is not ECDsa ecdsa)
        {
            throw new InvalidOperationException("Selected JWT-bearer signing algorithm requires an ECDSA private key");
        }

#if NETSTANDARD2_0
        byte[] derSignature = ecdsa.SignData(signingInput, hashAlgorithm);
        return DerEcdsaSignatureToIeeeP1363(derSignature, checked((ecdsa.KeySize + 7) / 8));
#else
        return ecdsa.SignData(signingInput, hashAlgorithm, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
#endif
    }

#if NETSTANDARD2_0
    private static byte[] DerEcdsaSignatureToIeeeP1363(ReadOnlySpan<byte> signature, int componentLength)
    {
        if (signature.Length == componentLength * 2)
        {
            return signature.ToArray();
        }

        int offset = 0;
        if (ReadDerByte(signature, ref offset) != 0x30)
        {
            throw new CryptographicException("Invalid ECDSA signature sequence.");
        }

        int sequenceLength = ReadDerLength(signature, ref offset);
        if (sequenceLength != signature.Length - offset)
        {
            throw new CryptographicException("Invalid ECDSA signature sequence length.");
        }

        ReadOnlySpan<byte> r = ReadDerInteger(signature, ref offset);
        ReadOnlySpan<byte> s = ReadDerInteger(signature, ref offset);
        if (offset != signature.Length)
        {
            throw new CryptographicException("Invalid trailing ECDSA signature data.");
        }

        byte[] result = new byte[checked(componentLength * 2)];
        CopyDerIntegerToFixedWidth(r, result.AsSpan(0, componentLength));
        CopyDerIntegerToFixedWidth(s, result.AsSpan(componentLength, componentLength));
        return result;
    }

    private static ReadOnlySpan<byte> ReadDerInteger(ReadOnlySpan<byte> source, ref int offset)
    {
        if (ReadDerByte(source, ref offset) != 0x02)
        {
            throw new CryptographicException("Invalid ECDSA signature integer.");
        }

        int length = ReadDerLength(source, ref offset);
        if (length <= 0 || source.Length - offset < length)
        {
            throw new CryptographicException("Invalid ECDSA signature integer length.");
        }

        ReadOnlySpan<byte> value = source.Slice(offset, length);
        offset += length;
        return value;
    }

    private static int ReadDerLength(ReadOnlySpan<byte> source, ref int offset)
    {
        int first = ReadDerByte(source, ref offset);
        if ((first & 0x80) == 0)
        {
            return first;
        }

        int byteCount = first & 0x7F;
        if (byteCount is 0 or > 2 || source.Length - offset < byteCount)
        {
            throw new CryptographicException("Invalid ECDSA signature length.");
        }

        int length = 0;
        for (int index = 0; index < byteCount; index++)
        {
            length = (length << 8) | ReadDerByte(source, ref offset);
        }

        return length;
    }

    private static int ReadDerByte(ReadOnlySpan<byte> source, ref int offset)
    {
        if (offset >= source.Length)
        {
            throw new CryptographicException("Truncated ECDSA signature.");
        }

        return source[offset++];
    }

    private static void CopyDerIntegerToFixedWidth(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        while (source.Length > 0 && source[0] == 0)
        {
            source = source[1..];
        }

        if (source.Length > destination.Length)
        {
            throw new CryptographicException("ECDSA signature integer is too large.");
        }

        source.CopyTo(destination[^source.Length..]);
    }
#endif
}
