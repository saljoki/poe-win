# Pure rules for the ordinary-user probe in PackageDrill.ps1. Each function decides from its arguments
# only: nothing reads the machine, the network or a file. PackageDrill.ps1 copies this file, unchanged,
# to the top of the fixed probe script it writes under Program Files, so keep it ASCII and free of
# anything that needs another file. tests/PackageDrillChecks.ps1 runs these functions on Linux.

# The probe sent no client certificate, so the server answering 401 or 403 is a refusal. Any other HTTP
# answer, a success included, means the anonymous client got through and the drill fails.
function Test-PackageDrillAnonymousStatus([int]$Status) { return $Status -in 401,403 }

# Classifies the exception the anonymous HTTPS request threw. Found is false when no HttpRequestException
# is in the chain. Detail is the transport status written for the operator. Refused is true only for the
# closed list of forms in which Windows reports the mTLS server closing or refusing the handshake.
function Get-PackageDrillRefusal([Exception]$Exception) {
    $errorObject = $Exception
    while ($errorObject -isnot [Net.Http.HttpRequestException] -and $errorObject.InnerException) {
        $errorObject = $errorObject.InnerException
    }
    if ($errorObject -isnot [Net.Http.HttpRequestException]) {
        return [pscustomobject]@{ Found = $false; Detail = $null; Refused = $false }
    }
    $kind = $errorObject.HttpRequestError.ToString()
    $cause = $errorObject
    $types = @($cause.GetType().Name)
    while ($cause.InnerException) { $cause = $cause.InnerException; $types += $cause.GetType().Name }
    $chain = $types -join '/'
    $causeCode = if ($cause -is [Net.Sockets.SocketException]) { $cause.SocketErrorCode.ToString() } else { $cause.GetType().Name }
    $native = if ($cause -is [ComponentModel.Win32Exception]) { $cause.NativeErrorCode.ToString('X8') } else { $cause.HResult.ToString('X8') }
    $detail = "$kind $causeCode $native $chain"
    # SSPI codes for a handshake the server refused: SEC_E_LOGON_DENIED, SEC_E_NO_CREDENTIALS,
    # SEC_E_ILLEGAL_MESSAGE and SEC_E_CERT_UNKNOWN. The list is closed: any other Win32 code, such as
    # SEC_E_UNTRUSTED_ROOT, is not accepted by these two rules.
    $sspiRefusal = $cause -is [ComponentModel.Win32Exception] -and $native -in '8009030C','8009030E','80090326','80090327'
    # A completed TCP connection to this live mTLS server may close during TLS or before its first HTTP response.
    # Depending on handshake timing, Windows reports an SSPI refusal under an AuthenticationException, or with
    # HttpRequestError Unknown directly under an IOException (issue #76).
    $refused = $kind -in 'SecureConnectionError','ResponseEnded' -or
        ($kind -eq 'ConnectionError' -and $causeCode -in 'ConnectionReset','ConnectionAborted') -or
        ($detail -ceq 'Unknown ConnectionAborted 00002745 HttpRequestException/IOException/SocketException') -or
        ($sspiRefusal -and 'AuthenticationException' -in $types) -or
        ($sspiRefusal -and $kind -ceq 'Unknown' -and $chain -ceq 'HttpRequestException/IOException/Win32Exception')
    return [pscustomobject]@{ Found = $true; Detail = $detail; Refused = [bool]$refused }
}
