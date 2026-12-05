# TUF client source

The `src/` directory is Tuf 1.1.1 from sigstore-dotnet commit
`c0f5ff9747aa9b00c45a964dca275be4066cd489`, licensed under MIT (`LICENSE.txt`).
`source-lock.json` records the original archive and every original source hash.
`slh-dsa.patch` is the only change to upstream C# source. The local project targets
the manager's .NET version and pins BouncyCastle.Cryptography 2.7.0.

The patch adds `slh-dsa` / `wpilib-slh-dsa-sha2-256s/1` verification using Bouncy
Castle's pure FIPS 205 implementation, SPKI public PEM, canonical TUF bytes and the
ASCII context `wpilib-tuf-root-v1`. This is a WPILib extension, not a standardized
TUF signing scheme. Root thresholds, rotation, expiry, rollback checks, caching
and ML-DSA TAP 21 v1 verification remain upstream code.

Python uses the matching securesystemslib adapter in
`tooling/installer_tooling/root_signing.py`. `tests/test_post_quantum.py` tests the
wire format and `tools/check_post_quantum.py` exercises the .NET verifier with
Python-generated signatures and real TUF refresh/rotation. The source-lock test
ensures this patch accounts for every upstream source change. Keep the source
lock, patch and license together when upgrading. Remove this local copy when an
upstream release supports the required scheme or a suitable verifier extension.
