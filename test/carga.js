import http from 'k6/http';
import { sleep } from 'k6';
import exec from 'k6/execution';
import { Counter, Rate, Trend } from 'k6/metrics';

const ledger = (__ENV.LEDGER_URL || 'http://127.0.0.1:8081').replace(/\/$/, '');
const consolidador = (__ENV.CONSOLIDATOR_URL || 'http://127.0.0.1:8082').replace(/\/$/, '');
const path = '/v1/merchants/loja-demo';
const token = __ENV.TOKEN_LOJA_DEMO;
if (!token) throw new Error('Defina TOKEN_LOJA_DEMO com um access token JWT válido.');
const params = { headers: { Authorization: 'Bearer ' + token }, timeout: '2s', redirects: 0 };

const duration = Number(__ENV.LOAD_SECONDS ?? '20');
if (!Number.isInteger(duration) || duration < 5 || duration > 120) {
    throw new Error('LOAD_SECONDS deve ser um inteiro entre 5 e 120.');
}

const historyDays = 180;
const historyBalance = 750 * historyDays;
const day = offset => new Date(Date.UTC(2000, 0, 1 + offset)).toISOString().slice(0, 10);
const liveDay = day(historyDays);
const reads = duration * 50;
const writes = duration * 5;
const readsSent = new Counter('consultas_enviadas');
const readLost = new Rate('perda_consulta');
const latency = new Trend('latencia_consulta', true);
const writesAccepted = new Counter('creditos_aceitos');
const projectionObserved = new Counter('leituras_com_projecao');

export const options = {
    setupTimeout: '3m',
    teardownTimeout: '35s',
    scenarios: {
        consultas: { executor: 'constant-arrival-rate', exec: 'consultar', rate: 50,
            timeUnit: '1s', duration: duration + 's', preAllocatedVUs: 105, gracefulStop: '3s' },
        creditos: { executor: 'constant-arrival-rate', exec: 'creditar', rate: 5,
            timeUnit: '1s', duration: duration + 's', preAllocatedVUs: 12, gracefulStop: '3s' },
    },
    thresholds: {
        dropped_iterations: ['count==0'],
        consultas_enviadas: ['count==' + reads],
        perda_consulta: ['rate<=0.05'],
        creditos_aceitos: ['count==' + writes],
        leituras_com_projecao: ['count>0'],
    },
};

export function setup() {
    const initial = balance(liveDay);
    if (!initial || initial.lastProjectedAt !== null) throw new Error('Use uma base de demonstração nova.');
    for (let i = 0; i < historyDays; i++) {
        if (!write(day(i), 'CREDIT', '1000', i * 2) || !write(day(i), 'DEBIT', '250', i * 2 + 1)) {
            throw new Error('Falha ao preparar o histórico em ' + day(i) + '.');
        }
    }
    waitBalance(0, 0, 0, historyBalance);
}

export function consultar() {
    const index = exec.scenario.iterationInTest;
    if (index >= reads) return;
    readsSent.add(1);
    const live = index % 10 === 0;
    const offset = live ? historyDays : (index - 1 - Math.floor(index / 10)) % historyDays;
    const report = balance(day(offset), true);
    const count = live && report ? Number(report.entryCount) : 0;
    const valid = live
        ? Number.isInteger(count) && count >= 0 && count <= writes && exact(report, 25 * count, 0, count, historyBalance)
        : exact(report, 1000, 250, 2, 750 * offset);
    readLost.add(!valid);
    projectionObserved.add(valid && live && count > 0 ? 1 : 0);
}

export function creditar() {
    const index = exec.scenario.iterationInTest;
    if (index >= writes) return;
    const key = historyDays * 2 + index;
    writesAccepted.add(write(liveDay, 'CREDIT', '25', key) ? 1 : 0);
}

export function teardown() {
    waitBalance(25 * writes, 0, writes, historyBalance);
    console.log('Saldo final conciliado: ' + (historyBalance + 25 * writes) + ' centavos.');
}

function balance(date, measure = false) {
    const response = http.get(consolidador + path + '/daily-balances/' + date, params);
    if (measure) latency.add(response.timings.duration);
    if (response.status !== 200) return null;
    try {
        const body = response.json();
        if (body.merchantId === 'loja-demo' && body.businessDate === date
            && body.currency === 'BRL' && body.consistency === 'EVENTUAL') return body;
    } catch { /* JSON inválido conta como perda. */ }
    return null;
}

function exact(report, credits, debits, count, opening) {
    return !!report && report.creditsMinor === String(credits) && report.debitsMinor === String(debits)
        && report.entryCount === String(count) && report.netMinor === String(credits - debits)
        && report.openingBalanceMinor === String(opening)
        && report.closingBalanceMinor === String(opening + credits - debits);
}

function write(date, direction, amountMinor, id) {
    const key = '3fd62cc9-6ad1-4fab-898e-' + String(id).padStart(12, '0');
    const response = http.post(ledger + path + '/entries', JSON.stringify({ businessDate: date, direction, amountMinor }), {
        ...params, headers: { ...params.headers, 'Content-Type': 'application/json', 'Idempotency-Key': key },
    });
    if (response.status !== 201) return false;
    try { return typeof response.json('id') === 'string'; }
    catch { return false; }
}

function waitBalance(credits, debits, count, opening) {
    const deadline = Date.now() + 30000;
    while (Date.now() < deadline) {
        if (exact(balance(liveDay), credits, debits, count, opening)) return;
        sleep(0.1);
    }
    exec.test.abort('O saldo projetado divergiu do valor esperado.');
}
