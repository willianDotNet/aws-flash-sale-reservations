import { useEffect, useMemo, useState } from 'react';

interface Campaign {
  id: string;
  sku: string;
  title: string;
  description: string;
  originalPriceCents: number;
  flashPriceCents: number;
  reservationTtlSeconds: number;
  startsAtUtc: string;
  endsAtUtc: string;
  status: string;
  totalUnits: number;
  availableUnits: number;
  reservedUnits: number;
}

interface ReservationItem {
  id: string;
  campaignId: string;
  sku: string;
  customerId: string;
  quantity: number;
  idempotencyKey: string;
  status: string;
  failureReason?: string;
  receiptS3Key?: string;
  createdAtUtc: string;
  expiresAtUtc: string;
  processedAtUtc?: string;
}

interface DlqItem {
  messageId: string;
  rawPayload: string;
  reason: string;
  failedAtUtc: string;
  receiveCount: number;
}

const API_BASE = import.meta.env.VITE_API_URL ?? '';

function formatBrl(cents: number): string {
  return (cents / 100).toLocaleString('pt-BR', { style: 'currency', currency: 'BRL' });
}

export default function App() {
  const [campaigns, setCampaigns] = useState<Campaign[]>([]);
  const [reservations, setReservations] = useState<ReservationItem[]>([]);
  const [dlqItems, setDlqItems] = useState<DlqItem[]>([]);
  const [customerId, setCustomerId] = useState('cliente-vip-01');
  const [quantity, setQuantity] = useState(1);
  const [idempotencyKey, setIdempotencyKey] = useState(() => `idem-${crypto.randomUUID().slice(0, 8)}`);
  const [lastResponse, setLastResponse] = useState<string>('');
  const [countdown, setCountdown] = useState<string>('--:--:--');
  const [busy, setBusy] = useState(false);

  const activeCampaign = campaigns[0];

  const loadState = async () => {
    try {
      const [cRes, rRes, dRes] = await Promise.all([
        fetch(`${API_BASE}/api/campaigns`),
        fetch(`${API_BASE}/api/reservations`),
        fetch(`${API_BASE}/api/dlq`),
      ]);
      if (cRes.ok) setCampaigns(await cRes.json());
      if (rRes.ok) setReservations(await rRes.json());
      if (dRes.ok) setDlqItems(await dRes.json());
    } catch {
      // Ignored during startup
    }
  };

  useEffect(() => {
    void loadState();
    const poll = setInterval(() => void loadState(), 1500);
    return () => clearInterval(poll);
  }, []);

  useEffect(() => {
    if (!activeCampaign) return;
    const tick = () => {
      const diff = Math.max(0, new Date(activeCampaign.endsAtUtc).getTime() - Date.now());
      const h = Math.floor(diff / 3600000);
      const m = Math.floor((diff % 3600000) / 60000);
      const s = Math.floor((diff % 60000) / 1000);
      setCountdown(
        `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`,
      );
    };
    tick();
    const timer = setInterval(tick, 1000);
    return () => clearInterval(timer);
  }, [activeCampaign?.endsAtUtc]);

  const stockPct = useMemo(() => {
    if (!activeCampaign || activeCampaign.totalUnits === 0) return 0;
    return Math.round((activeCampaign.availableUnits / activeCampaign.totalUnits) * 100);
  }, [activeCampaign]);

  const submitReservation = async (customKey?: string, customCustomer?: string) => {
    if (!activeCampaign) return;
    const key = customKey ?? idempotencyKey;
    const res = await fetch(`${API_BASE}/api/reservations`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'Idempotency-Key': key,
      },
      body: JSON.stringify({
        campaignId: activeCampaign.id,
        customerId: customCustomer ?? customerId,
        quantity,
        idempotencyKey: key,
      }),
    });
    const body = await res.json();
    setLastResponse(`HTTP ${res.status}: ${JSON.stringify(body)}`);
    await loadState();
  };

  const simulateBurst = async () => {
    if (!activeCampaign) return;
    setBusy(true);
    try {
      const requests = Array.from({ length: 15 }, (_, idx) => {
        const key = `burst-${Date.now()}-${idx}`;
        return fetch(`${API_BASE}/api/reservations`, {
          method: 'POST',
          headers: {
            'Content-Type': 'application/json',
            'Idempotency-Key': key,
          },
          body: JSON.stringify({
            campaignId: activeCampaign.id,
            customerId: `burst-user-${idx + 1}`,
            quantity: 1,
            idempotencyKey: key,
          }),
        });
      });
      const responses = await Promise.all(requests);
      const accepted = responses.filter((r) => r.status === 202).length;
      const throttled = responses.filter((r) => r.status === 429).length;
      setLastResponse(`Rajada de 15 cliques: ${accepted} aceitos na fila, ${throttled} limitados (HTTP 429).`);
      await loadState();
    } finally {
      setBusy(false);
    }
  };

  const resetCampaign = async () => {
    if (!activeCampaign) return;
    await fetch(`${API_BASE}/api/campaigns/${activeCampaign.id}/reset`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ totalUnits: 25 }),
    });
    setIdempotencyKey(`idem-${crypto.randomUUID().slice(0, 8)}`);
    setLastResponse('Campanha reiniciada para 25 unidades.');
    await loadState();
  };

  const simulatePoison = async () => {
    await fetch(`${API_BASE}/api/dlq/simulate-poison`, { method: 'POST' });
    setLastResponse('Mensagem inválida enviada para a fila e roteada para a DLQ.');
    await loadState();
  };

  const expireStale = async () => {
    const res = await fetch(`${API_BASE}/api/admin/expire-stale`, { method: 'POST' });
    const data = await res.json();
    setLastResponse(`Varredura TTL executada: ${data.expiredCount} reserva(s) expirada(s).`);
    await loadState();
  };

  return (
    <div className="container">
      <header className="header">
        <div>
          <h1 style={{ margin: 0, fontSize: 24 }}>⚡ FlashDrop — Promoção Relâmpago</h1>
          <p style={{ margin: '4px 0 0', color: '#94a3b8', fontSize: 14 }}>
            API .NET 10 + Fila SQS/Channel + Worker Lambda + Estoque Transacional PostgreSQL
          </p>
        </div>
        <span className="badge">Encerra em {countdown}</span>
      </header>

      {activeCampaign ? (
        <div className="grid">
          <section className="card">
            <div className="row" style={{ justifyContent: 'space-between' }}>
              <span className="badge">{activeCampaign.sku}</span>
              <span className={`status-pill status-${activeCampaign.status === 'Active' ? 'Confirmed' : 'RejectedSoldOut'}`}>
                {activeCampaign.status}
              </span>
            </div>

            <h2 style={{ marginTop: 12, marginBottom: 6 }}>{activeCampaign.title}</h2>
            <p style={{ color: '#94a3b8', fontSize: 14 }}>{activeCampaign.description}</p>

            <div className="row" style={{ margin: '14px 0' }}>
              <span style={{ textDecoration: 'line-through', color: '#64748b' }}>
                {formatBrl(activeCampaign.originalPriceCents)}
              </span>
              <span style={{ fontSize: 26, fontWeight: 700, color: '#4ade80' }}>
                {formatBrl(activeCampaign.flashPriceCents)}
              </span>
            </div>

            <div>
              <div className="row" style={{ justifyContent: 'space-between', fontSize: 13 }}>
                <span>Disponível: <strong>{activeCampaign.availableUnits}</strong> / {activeCampaign.totalUnits}</span>
                <span>Reservado: <strong>{activeCampaign.reservedUnits}</strong></span>
              </div>
              <div className="progress-track">
                <div className="progress-fill" style={{ width: `${stockPct}%` }} />
              </div>
            </div>

            <div style={{ marginTop: 18, display: 'grid', gap: 10 }}>
              <div className="row">
                <input
                  className="input"
                  value={customerId}
                  onChange={(e) => setCustomerId(e.target.value)}
                  placeholder="ID do cliente"
                />
                <input
                  className="input"
                  type="number"
                  min={1}
                  max={5}
                  value={quantity}
                  onChange={(e) => setQuantity(Number(e.target.value))}
                  style={{ width: 80 }}
                />
                <input
                  className="input"
                  value={idempotencyKey}
                  onChange={(e) => setIdempotencyKey(e.target.value)}
                  placeholder="Idempotency-Key"
                />
              </div>

              <div className="row">
                <button className="btn" disabled={busy} onClick={() => void submitReservation()}>
                  Reservar Unidade
                </button>
                <button
                  className="btn btn-secondary"
                  disabled={busy}
                  onClick={() => void submitReservation(idempotencyKey)}
                  title="Reenvia exatamente a mesma Idempotency-Key"
                >
                  Testar Replay Idempotente
                </button>
                <button className="btn btn-warn" disabled={busy} onClick={() => void simulateBurst()}>
                  Simular Rajada (15x)
                </button>
              </div>
            </div>

            {lastResponse && (
              <pre style={{ marginTop: 14, padding: 10, background: '#0f172a', borderRadius: 8, fontSize: 12, overflowX: 'auto' }}>
                {lastResponse}
              </pre>
            )}
          </section>

          <section className="card">
            <h3 style={{ marginTop: 0 }}>Painel Operacional &amp; Confiabilidade</h3>
            <div className="row" style={{ marginBottom: 14 }}>
              <button className="btn btn-secondary" onClick={() => void resetCampaign()}>
                Resetar Lote (25 un.)
              </button>
              <button className="btn btn-danger" onClick={() => void simulatePoison()}>
                Simular Poison Message (DLQ)
              </button>
              <button className="btn btn-secondary" onClick={() => void expireStale()}>
                Expirar TTLs
              </button>
            </div>

            <h4 style={{ marginBottom: 8 }}>Dead Letter Queue ({dlqItems.length})</h4>
            {dlqItems.length === 0 ? (
              <p style={{ color: '#64748b', fontSize: 13 }}>Nenhuma mensagem na DLQ.</p>
            ) : (
              <ul style={{ paddingLeft: 18, fontSize: 12, color: '#fca5a5' }}>
                {dlqItems.slice(0, 5).map((item) => (
                  <li key={item.messageId}>
                    <strong>{item.messageId}</strong>: {item.reason} (tentativas: {item.receiveCount})
                  </li>
                ))}
              </ul>
            )}

            <h4 style={{ marginTop: 16, marginBottom: 8 }}>Últimas Reservas ({reservations.length})</h4>
            <div style={{ maxHeight: 280, overflowY: 'auto' }}>
              <table>
                <thead>
                  <tr>
                    <th>Cliente</th>
                    <th>Qtd</th>
                    <th>Status</th>
                    <th>Recibo S3</th>
                  </tr>
                </thead>
                <tbody>
                  {reservations.slice(0, 15).map((r) => (
                    <tr key={r.id}>
                      <td>{r.customerId}</td>
                      <td>{r.quantity}</td>
                      <td>
                        <span className={`status-pill status-${r.status}`}>{r.status}</span>
                      </td>
                      <td style={{ fontSize: 11, color: '#94a3b8' }}>
                        {r.receiptS3Key ? r.receiptS3Key.split('/').pop() : r.failureReason ?? '—'}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </section>
        </div>
      ) : (
        <div className="card">Carregando campanha de oferta relâmpago...</div>
      )}
    </div>
  );
}
