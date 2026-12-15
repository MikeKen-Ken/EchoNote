#!/bin/bash
# Makes "Flora Dev", a self-signed code-signing certificate in the login keychain, once per Mac.
# scripts/mac-app.sh and mac-cli.sh sign with it when it is there: the signature then stays the same
# from build to build, and macOS keeps the app's permissions (microphone, system audio, input
# monitoring) instead of asking again after every rebuild. For development only: releases are signed
# in CI with the fixed "Flora Release" certificate (secrets MAC_SIGN_P12 / MAC_SIGN_PASSWORD).
set -euo pipefail
name="Flora Dev"
if security find-certificate -c "$name" >/dev/null 2>&1; then echo "$name is already in the keychain"; exit 0; fi
dir="$(mktemp -d)"
trap 'rm -rf "$dir"' EXIT
cat > "$dir/cert.cnf" <<CNF
[req]
distinguished_name = dn
x509_extensions = ext
prompt = no
[dn]
CN = $name
[ext]
basicConstraints = critical,CA:false
keyUsage = critical,digitalSignature
extendedKeyUsage = critical,codeSigning
CNF
pass="$(openssl rand -hex 16)"
openssl req -x509 -newkey rsa:2048 -nodes -keyout "$dir/key.pem" -out "$dir/cert.pem" -days 3650 -config "$dir/cert.cnf" 2>/dev/null
# -legacy: the keychain can't read OpenSSL 3's default PKCS#12 encryption (LibreSSL has no such flag).
legacy=""; openssl pkcs12 -help 2>&1 | grep -q -- -legacy && legacy="-legacy"
openssl pkcs12 -export $legacy -out "$dir/dev.p12" -inkey "$dir/key.pem" -in "$dir/cert.pem" -name "$name" -passout "pass:$pass"
security import "$dir/dev.p12" -k "$HOME/Library/Keychains/login.keychain-db" -P "$pass" -T /usr/bin/codesign
echo "$name created: the next scripts/mac-app.sh build is signed with it (grant the permissions once more)"
