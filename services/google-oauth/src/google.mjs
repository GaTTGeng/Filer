export const DRIVE_SCOPE = 'https://www.googleapis.com/auth/drive';
const GOOGLE_AUTH_URL = 'https://accounts.google.com/o/oauth2/v2/auth';
const GOOGLE_TOKEN_URL = 'https://oauth2.googleapis.com/token';
const GOOGLE_USERINFO_URL = 'https://openidconnect.googleapis.com/v1/userinfo';

export function buildIdentityAuthUrl({ clientId, redirectUri, state }) {
  const url = new URL(GOOGLE_AUTH_URL);
  url.searchParams.set('client_id', clientId);
  url.searchParams.set('redirect_uri', redirectUri);
  url.searchParams.set('response_type', 'code');
  url.searchParams.set('scope', 'openid email profile');
  url.searchParams.set('prompt', 'select_account');
  url.searchParams.set('state', state);
  return url.toString();
}

export function buildDriveAuthUrl({ clientId, redirectUri, state, loginHint }) {
  const url = new URL(GOOGLE_AUTH_URL);
  url.searchParams.set('client_id', clientId);
  url.searchParams.set('redirect_uri', redirectUri);
  url.searchParams.set('response_type', 'code');
  url.searchParams.set('scope', `openid email ${DRIVE_SCOPE}`);
  url.searchParams.set('access_type', 'offline');
  url.searchParams.set('prompt', 'consent');
  url.searchParams.set('include_granted_scopes', 'false');
  if (loginHint) url.searchParams.set('login_hint', loginHint);
  url.searchParams.set('state', state);
  return url.toString();
}

export async function exchangeAuthCode({ clientId, clientSecret, redirectUri, code }, fetchImpl = fetch) {
  const body = new URLSearchParams({
    client_id: clientId,
    client_secret: clientSecret,
    redirect_uri: redirectUri,
    code,
    grant_type: 'authorization_code',
  });
  const res = await fetchImpl(GOOGLE_TOKEN_URL, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded', Accept: 'application/json' },
    body: body.toString(),
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok || typeof data.access_token !== 'string' || !data.access_token) {
    return { ok: false, error: typeof data.error === 'string' ? data.error : 'token_exchange_failed' };
  }
  return {
    ok: true,
    accessToken: data.access_token,
    refreshToken: typeof data.refresh_token === 'string' && data.refresh_token ? data.refresh_token : null,
    expiresIn: Number.isFinite(Number(data.expires_in)) ? Number(data.expires_in) : 3600,
    scope: typeof data.scope === 'string' ? data.scope : '',
  };
}

export async function fetchGoogleUserInfo(accessToken, fetchImpl = fetch) {
  const res = await fetchImpl(GOOGLE_USERINFO_URL, {
    headers: { Authorization: `Bearer ${accessToken}`, Accept: 'application/json' },
  });
  if (!res.ok) return null;
  const info = await res.json().catch(() => null);
  if (!info || typeof info.sub !== 'string' || !info.sub || typeof info.email !== 'string' || !info.email) {
    return null;
  }
  if (info.email_verified !== true) return null;
  return {
    sub: info.sub,
    email: info.email.trim().toLowerCase(),
    name: typeof info.name === 'string' ? info.name.trim().slice(0, 80) : '',
  };
}

export async function refreshGoogleAccessToken({ clientId, clientSecret, refreshToken }, fetchImpl = fetch) {
  const body = new URLSearchParams({
    client_id: clientId,
    client_secret: clientSecret,
    refresh_token: refreshToken,
    grant_type: 'refresh_token',
  });
  const res = await fetchImpl(GOOGLE_TOKEN_URL, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded', Accept: 'application/json' },
    body: body.toString(),
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok || typeof data.access_token !== 'string' || !data.access_token) {
    const errCode = typeof data.error === 'string' ? data.error : 'refresh_failed';
    return { ok: false, status: res.status, error: errCode };
  }
  return {
    ok: true,
    accessToken: data.access_token,
    expiresIn: Number.isFinite(Number(data.expires_in)) ? Number(data.expires_in) : 3600,
    tokenType: typeof data.token_type === 'string' ? data.token_type : 'Bearer',
  };
}
