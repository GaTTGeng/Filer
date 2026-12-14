const DEFAULT_API_BASE = 'https://domain-api.digitalplat.org/api/v1';
const DEFAULT_RENEW_BEFORE_DAYS = 115;

export function parseExpiryDateUtc(raw) {
  if (typeof raw !== 'string') return null;
  const trimmed = raw.trim();
  const compact = /^(\d{4})(\d{2})(\d{2})$/.exec(trimmed);
  if (compact) {
    return Date.UTC(Number(compact[1]), Number(compact[2]) - 1, Number(compact[3]));
  }
  const iso = /^(\d{4})-(\d{2})-(\d{2})/.exec(trimmed);
  if (iso) {
    return Date.UTC(Number(iso[1]), Number(iso[2]) - 1, Number(iso[3]));
  }
  return null;
}

export async function runDomainAutoRenew(env, { now = Date.now(), fetchImpl = fetch } = {}) {
  const token = env.DIGITALPLAT_API_TOKEN;
  if (!token) return { skipped: true, reason: 'missing_token', domains: [] };

  const apiBase = (env.DIGITALPLAT_API_BASE || DEFAULT_API_BASE).replace(/\/+$/, '');
  const renewBeforeDays = Number(env.DIGITALPLAT_RENEW_BEFORE_DAYS ?? DEFAULT_RENEW_BEFORE_DAYS);
  const headers = {
    Authorization: `Bearer ${token}`,
    Accept: 'application/json',
  };

  const listRes = await fetchImpl(`${apiBase}/domains`, { headers });
  if (!listRes.ok) {
    throw new Error(`DigitalPlat list domains failed (${listRes.status})`);
  }
  const listJson = await listRes.json();
  const rows = Array.isArray(listJson?.data) ? listJson.data : [];
  const checkedAt = new Date(now).toISOString();
  const summary = [];

  for (const item of rows) {
    const domain = typeof item?.domain === 'string' ? item.domain.trim() : '';
    if (!domain) continue;
    const expiryMs = parseExpiryDateUtc(item.expires_at);
    const daysRemaining = expiryMs !== null ? Math.floor((expiryMs - now) / 86_400_000) : null;

    let action = 'checked';
    let result = 'outside_window';

    if (expiryMs === null) {
      result = 'no_expiry';
    } else if (item.slot_type && item.slot_type !== 'free') {
      result = `skipped_slot_${item.slot_type}`;
    } else if (daysRemaining <= renewBeforeDays) {
      action = 'renew';
      const renewRes = await fetchImpl(`${apiBase}/domains/${encodeURIComponent(domain)}/renew`, {
        method: 'POST',
        headers: { ...headers, 'Content-Type': 'application/json' },
        body: JSON.stringify({ renewal_type: 'free', years: 1 }),
      });
      if (renewRes.ok) {
        result = 'renewed';
      } else {
        result = `error_${renewRes.status}`;
      }
    }

    if (env.DB) {
      await env.DB.prepare(
        `INSERT INTO domain_renewals (domain, expires_at, days_remaining, last_checked_at, last_action, last_result)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6)
         ON CONFLICT(domain) DO UPDATE SET
           expires_at = excluded.expires_at,
           days_remaining = excluded.days_remaining,
           last_checked_at = excluded.last_checked_at,
           last_action = excluded.last_action,
           last_result = excluded.last_result`
      )
        .bind(domain, item.expires_at ?? null, daysRemaining, checkedAt, action, result)
        .run();
    }

    summary.push({ domain, expiresAt: item.expires_at ?? null, daysRemaining, action, result });
  }

  return { checkedAt, domains: summary };
}
