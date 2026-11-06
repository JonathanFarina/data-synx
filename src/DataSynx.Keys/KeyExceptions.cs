using System.Security.Cryptography;

namespace DataSynx.Keys;

/// <summary>A wrapped or sealed key couldn't be opened: wrong key, wrong context, or tampered data.</summary>
public class KeyUnwrapException : CryptographicException
{
    /// <summary>Creates the exception.</summary>
    public KeyUnwrapException()
        : base("The key could not be unwrapped.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public KeyUnwrapException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public KeyUnwrapException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The password is wrong: the account master key didn't unwrap.</summary>
public sealed class WrongPasswordException : KeyUnwrapException
{
    /// <summary>Creates the exception.</summary>
    public WrongPasswordException()
        : base("The password is incorrect.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public WrongPasswordException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public WrongPasswordException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A well-formed recovery key that doesn't belong to this account.</summary>
public sealed class WrongRecoveryKeyException : KeyUnwrapException
{
    /// <summary>Creates the exception.</summary>
    public WrongRecoveryKeyException()
        : base("The recovery key does not belong to this account.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public WrongRecoveryKeyException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public WrongRecoveryKeyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Recovery-key text that isn't a valid 24-word key (unknown word, wrong count or bad checksum).</summary>
public sealed class InvalidRecoveryKeyException : FormatException
{
    /// <summary>Creates the exception.</summary>
    public InvalidRecoveryKeyException()
        : base("The recovery key is not valid.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public InvalidRecoveryKeyException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public InvalidRecoveryKeyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
