#!/usr/bin/env bash
# Credenciais sintéticas e uma CA descartável, apenas para a demonstração.
set -euo pipefail
cd "$(dirname "$0")/.."
dir=.local-security
umask 077
if [ -e "$dir" ]; then
  echo "A pasta $dir já existe. Preserve-a enquanto os contêineres estiverem em execução." >&2
  exit 1
fi
mkdir "$dir"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
openssl rand -base64 32 > "$dir/jwt.key"
openssl req -new -x509 -newkey rsa:2048 -nodes -days 7 -sha256 \
  -subj "/CN=Fluxo Caixa Local CA" -keyout "$tmp/ca.key" -out "$dir/ca.pem" \
  -addext "basicConstraints=critical,CA:TRUE,pathlen:0" \
  -addext "keyUsage=critical,keyCertSign,cRLSign"
openssl req -new -newkey rsa:2048 -nodes -subj "/CN=consolidator" \
  -keyout "$tmp/server.key" -out "$tmp/server.csr"
printf '%s\n' 'basicConstraints=critical,CA:FALSE' 'keyUsage=critical,digitalSignature,keyEncipherment' \
  'extendedKeyUsage=serverAuth' 'subjectAltName=DNS:consolidator,DNS:localhost,IP:127.0.0.1' > "$tmp/server.ext"
openssl x509 -req -sha256 -days 7 -in "$tmp/server.csr" -CA "$dir/ca.pem" -CAkey "$tmp/ca.key" \
  -CAcreateserial -CAserial "$tmp/ca.srl" -extfile "$tmp/server.ext" -out "$tmp/server.crt"
openssl req -new -newkey rsa:2048 -nodes -subj "/CN=relay" \
  -keyout "$tmp/client.key" -out "$tmp/client.csr"
printf '%s\n' 'basicConstraints=critical,CA:FALSE' 'keyUsage=critical,digitalSignature' \
  'extendedKeyUsage=clientAuth' > "$tmp/client.ext"
openssl x509 -req -sha256 -days 7 -in "$tmp/client.csr" -CA "$dir/ca.pem" -CAkey "$tmp/ca.key" \
  -CAserial "$tmp/ca.srl" -extfile "$tmp/client.ext" -out "$tmp/client.crt"
server_password=${SERVER_CERT_PASSWORD:-local-demo-only}
client_password=${CLIENT_CERT_PASSWORD:-local-demo-only}
openssl pkcs12 -export -inkey "$tmp/server.key" -in "$tmp/server.crt" -certfile "$dir/ca.pem" \
  -passout "pass:$server_password" -out "$dir/server.pfx"
openssl pkcs12 -export -inkey "$tmp/client.key" -in "$tmp/client.crt" -certfile "$dir/ca.pem" \
  -passout "pass:$client_password" -out "$dir/client.pfx"
openssl verify -CAfile "$dir/ca.pem" -purpose sslserver -verify_hostname consolidator "$tmp/server.crt"
openssl verify -CAfile "$dir/ca.pem" -purpose sslclient "$tmp/client.crt"
# O diretório pai é 0700; os arquivos montados individualmente são legíveis
# pelo usuário não-root dos contêineres. Apenas o relay recebe a chave cliente.
chmod 644 "$dir"/{jwt.key,ca.pem,server.pfx,client.pfx}
echo "Credenciais locais geradas. Execute docker compose up -d --build --wait."
