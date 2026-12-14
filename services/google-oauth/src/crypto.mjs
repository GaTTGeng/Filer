const encoder = new TextEncoder();
export const PBKDF2_ITERATIONS = 100_000;
const CLAIM_HKDF_INFO = encoder.encode('filer-google-oauth-claim-v1');

export function bytesToHex(bytes) {
  let out = '';
  for (let i = 0; i < bytes.length; i++) out += bytes[i].toString(16).padStart(2, '0');
  return out;
}

export function hexToBytes(hex) {
  if (typeof hex !== 'string' || hex.length % 2 !== 0 || !/^[0-9a-f]+$/i.test(hex)) {
    throw new Error('Invalid hex');
  }
  const bytes = new Uint8Array(hex.length / 2);
  for (let i = 0; i < bytes.length; i++) bytes[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  return bytes;
}

export function bytesToBase64(bytes) {
  let binary = '';
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return btoa(binary);
}

export function base64ToBytes(b64) {
  if (typeof b64 !== 'string') throw new Error('Invalid base64');
  const binary = atob(b64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

export function randomHex(byteLength) {
  const bytes = new Uint8Array(byteLength);
  crypto.getRandomValues(bytes);
  return bytesToHex(bytes);
}

export async function sha256Hex(input) {
  const data = typeof input === 'string' ? encoder.encode(input) : input;
  const digest = await crypto.subtle.digest('SHA-256', data);
  return bytesToHex(new Uint8Array(digest));
}

export function timingSafeEqualHex(a, b) {
  if (typeof a !== 'string' || typeof b !== 'string' || a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

export async function derivePasswordHash(password, saltHex, iterations = PBKDF2_ITERATIONS) {
  const keyMaterial = await crypto.subtle.importKey('raw', encoder.encode(password), 'PBKDF2', false, ['deriveBits']);
  const bits = await crypto.subtle.deriveBits(
    { name: 'PBKDF2', hash: 'SHA-256', salt: hexToBytes(saltHex), iterations },
    keyMaterial,
    256
  );
  return bytesToHex(new Uint8Array(bits));
}

export async function importDeviceEcdsaPublicKey(spkiB64) {
  const raw = base64ToBytes(spkiB64);
  if (raw.length < 60 || raw.length > 256) throw new Error('Invalid SPKI length');
  return crypto.subtle.importKey('spki', raw, { name: 'ECDSA', namedCurve: 'P-256' }, false, ['verify']);
}

export async function verifyDeviceSignature(spkiB64, signatureB64, message) {
  try {
    const key = await importDeviceEcdsaPublicKey(spkiB64);
    const sig = base64ToBytes(signatureB64);
    if (sig.length !== 64) return false;
    return await crypto.subtle.verify(
      { name: 'ECDSA', hash: 'SHA-256' },
      key,
      sig,
      encoder.encode(message)
    );
  } catch {
    return false;
  }
}

export async function validateClientEcdhPublicKey(spkiB64) {
  const raw = base64ToBytes(spkiB64);
  if (raw.length < 60 || raw.length > 256) throw new Error('Invalid ECDH SPKI length');
  return crypto.subtle.importKey('spki', raw, { name: 'ECDH', namedCurve: 'P-256' }, false, []);
}

export async function sealClaimPayload(clientEcdhSpkiB64, sessionId, payloadObj) {
  const clientPub = await validateClientEcdhPublicKey(clientEcdhSpkiB64);
  const serverKeyPair = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
  const sharedBits = await crypto.subtle.deriveBits(
    { name: 'ECDH', public: clientPub },
    serverKeyPair.privateKey,
    256
  );
  const hkdfBase = await crypto.subtle.importKey('raw', sharedBits, 'HKDF', false, ['deriveKey']);
  const aesKey = await crypto.subtle.deriveKey(
    {
      name: 'HKDF',
      hash: 'SHA-256',
      salt: encoder.encode(sessionId),
      info: CLAIM_HKDF_INFO,
    },
    hkdfBase,
    { name: 'AES-GCM', length: 256 },
    false,
    ['encrypt']
  );

  const iv = new Uint8Array(12);
  crypto.getRandomValues(iv);
  const plaintext = encoder.encode(JSON.stringify(payloadObj));
  const ciphertext = new Uint8Array(
    await crypto.subtle.encrypt(
      { name: 'AES-GCM', iv, additionalData: encoder.encode(sessionId), tagLength: 128 },
      aesKey,
      plaintext
    )
  );
  const serverPubSpki = new Uint8Array(await crypto.subtle.exportKey('spki', serverKeyPair.publicKey));
  return {
    serverPublicKeySpki: bytesToBase64(serverPubSpki),
    iv: bytesToBase64(iv),
    ciphertext: bytesToBase64(ciphertext),
  };
}
