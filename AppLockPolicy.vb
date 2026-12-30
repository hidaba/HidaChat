Option Strict On
Option Explicit On

Imports System
Imports System.Security.Cryptography
Imports System.Text

''' <summary>
''' Pure security and state policy for Application Lock with PIN / Master Password (TASK-0048).
''' Handles portable PBKDF2-SHA256 hashing, constant-time verification, startup/idle lock triggers,
''' and brute-force cooldown backoff.
''' </summary>
Public Module AppLockPolicy

    ''' <summary>Hash format prefix identifying PBKDF2-HMAC-SHA256 hashes.</summary>
    Public Const HashAlgorithmPrefix As String = "pbkdf2-sha256"

    ''' <summary>Default PBKDF2 iteration count for portable PIN/password derivation.</summary>
    Public Const DefaultIterations As Integer = 100000

    ''' <summary>Minimum accepted iteration count when verifying stored hashes.</summary>
    Public Const MinIterations As Integer = 10000

    ''' <summary>Random salt size in bytes.</summary>
    Public Const SaltSizeBytes As Integer = 16

    ''' <summary>Derived key size in bytes (256-bit).</summary>
    Public Const HashSizeBytes As Integer = 32

    ''' <summary>Minimum PIN or master password length.</summary>
    Public Const MinSecretLength As Integer = 4

    ''' <summary>Maximum PIN or master password length.</summary>
    Public Const MaxSecretLength As Integer = 128

    ''' <summary>Default idle timeout in minutes when App Lock is enabled.</summary>
    Public Const DefaultIdleTimeoutMinutes As Integer = 15

    ''' <summary>Maximum supported idle timeout in minutes (24 hours).</summary>
    Public Const MaxIdleTimeoutMinutes As Integer = 1440

    ''' <summary>
    ''' Validates whether a candidate PIN or master password meets length requirements.
    ''' </summary>
    Public Function IsValidSecret(secret As String) As Boolean
        If String.IsNullOrEmpty(secret) Then Return False
        If secret.Length < MinSecretLength OrElse secret.Length > MaxSecretLength Then Return False
        If String.IsNullOrWhiteSpace(secret) Then Return False
        Return True
    End Function

    ''' <summary>
    ''' Normalizes the configured idle timeout in minutes (0 = never, otherwise clamped to [1, 1440]).
    ''' </summary>
    Public Function NormalizeIdleTimeoutMinutes(minutes As Integer) As Integer
        If minutes <= 0 Then Return 0
        Return Math.Clamp(minutes, 1, MaxIdleTimeoutMinutes)
    End Function

    ''' <summary>
    ''' Generates a salted PBKDF2-HMAC-SHA256 hash string suitable for portable storage in settings.json.
    ''' Format: pbkdf2-sha256$iterations$base64Salt$base64Hash
    ''' </summary>
    Public Function HashSecret(secret As String, Optional iterations As Integer = DefaultIterations) As String
        If Not IsValidSecret(secret) Then
            Throw New ArgumentException($"PIN or password must be between {MinSecretLength} and {MaxSecretLength} non-whitespace characters.", NameOf(secret))
        End If

        Dim effectiveIterations = Math.Max(MinIterations, iterations)
        Dim salt = RandomNumberGenerator.GetBytes(SaltSizeBytes)
        Dim secretBytes = Encoding.UTF8.GetBytes(secret)
        Dim derived As Byte() = Nothing

        Try
            derived = Rfc2898DeriveBytes.Pbkdf2(secretBytes, salt, effectiveIterations, HashAlgorithmName.SHA256, HashSizeBytes)
            Return $"{HashAlgorithmPrefix}${effectiveIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(derived)}"
        Finally
            CryptographicOperations.ZeroMemory(secretBytes)
            If derived IsNot Nothing Then CryptographicOperations.ZeroMemory(derived)
        End Try
    End Function

    ''' <summary>
    ''' Checks whether a stored hash string matches the expected PBKDF2-SHA256 format.
    ''' </summary>
    Public Function IsValidHashFormat(storedHash As String) As Boolean
        Dim iterations As Integer = 0
        Dim salt As Byte() = Nothing
        Dim expectedHash As Byte() = Nothing
        Return TryParseStoredHash(storedHash, iterations, salt, expectedHash)
    End Function

    ''' <summary>
    ''' Verifies a candidate PIN or master password against a stored PBKDF2-SHA256 hash using constant-time comparison.
    ''' </summary>
    Public Function VerifySecret(candidate As String, storedHash As String) As Boolean
        If String.IsNullOrEmpty(candidate) OrElse String.IsNullOrWhiteSpace(storedHash) Then Return False

        Dim iterations As Integer = 0
        Dim salt As Byte() = Nothing
        Dim expectedHash As Byte() = Nothing
        If Not TryParseStoredHash(storedHash, iterations, salt, expectedHash) Then
            Return False
        End If

        Dim candidateBytes = Encoding.UTF8.GetBytes(candidate)
        Dim actualHash As Byte() = Nothing
        Try
            actualHash = Rfc2898DeriveBytes.Pbkdf2(candidateBytes, salt, iterations, HashAlgorithmName.SHA256, expectedHash.Length)
            Return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash)
        Catch
            Return False
        Finally
            CryptographicOperations.ZeroMemory(candidateBytes)
            If actualHash IsNot Nothing Then CryptographicOperations.ZeroMemory(actualHash)
        End Try
    End Function

    ''' <summary>
    ''' Returns True only when App Lock is enabled and has a valid stored password/PIN hash.
    ''' </summary>
    Public Function IsConfigured(enabled As Boolean, storedHash As String) As Boolean
        Return enabled AndAlso IsValidHashFormat(storedHash)
    End Function

    ''' <summary>
    ''' Returns True when the application should start in the locked state.
    ''' </summary>
    Public Function ShouldLockOnStartup(enabled As Boolean, lockOnStartup As Boolean, storedHash As String) As Boolean
        Return IsConfigured(enabled, storedHash) AndAlso lockOnStartup
    End Function

    ''' <summary>
    ''' Returns True when the application should lock due to inactivity.
    ''' </summary>
    Public Function ShouldLockForIdle(enabled As Boolean, idleMinutes As Integer, storedHash As String, elapsedIdle As TimeSpan) As Boolean
        If Not IsConfigured(enabled, storedHash) Then Return False
        Dim normalized = NormalizeIdleTimeoutMinutes(idleMinutes)
        If normalized <= 0 Then Return False
        Return elapsedIdle >= TimeSpan.FromMinutes(normalized)
    End Function

    ''' <summary>
    ''' Returns True when manual lock (e.g. Ctrl+L or title bar button) can be activated.
    ''' </summary>
    Public Function CanTriggerManualLock(enabled As Boolean, storedHash As String) As Boolean
        Return IsConfigured(enabled, storedHash)
    End Function

    ''' <summary>
    ''' Returns the cooldown delay in seconds after consecutive failed unlock attempts.
    ''' </summary>
    Public Function GetCooldownSeconds(failedAttempts As Integer) As Integer
        If failedAttempts < 5 Then Return 0
        If failedAttempts < 8 Then Return 5
        If failedAttempts < 10 Then Return 15
        Return 30
    End Function

    Private Function TryParseStoredHash(storedHash As String, ByRef iterations As Integer, ByRef salt As Byte(), ByRef expectedHash As Byte()) As Boolean
        iterations = 0
        salt = Nothing
        expectedHash = Nothing

        If String.IsNullOrWhiteSpace(storedHash) Then Return False
        Dim parts = storedHash.Trim().Split("$"c)
        If parts.Length <> 4 Then Return False
        If Not String.Equals(parts(0), HashAlgorithmPrefix, StringComparison.Ordinal) Then Return False

        If Not Integer.TryParse(parts(1), iterations) Then Return False
        If iterations < MinIterations OrElse iterations > 2000000 Then Return False

        Try
            salt = Convert.FromBase64String(parts(2))
            expectedHash = Convert.FromBase64String(parts(3))
        Catch
            salt = Nothing
            expectedHash = Nothing
            Return False
        End Try

        If salt Is Nothing OrElse salt.Length < 8 OrElse expectedHash Is Nothing OrElse expectedHash.Length <> HashSizeBytes Then
            salt = Nothing
            expectedHash = Nothing
            Return False
        End If

        Return True
    End Function

End Module
