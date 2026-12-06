"""
LINEARSTD2 BO - backtest autonomo. Le regole sono nel README.

I dati di mercato NON sono inclusi. Servono:
  --nq-csv      NQ a 1 minuto (CSV: Date,Time,Open,High,Low,Close; ora di Londra), per il periodo prima dei tick
  --mnq-candele MNQ a 1 minuto (parquet: m = minuti UTC dal 1970; o,h,l,c in tick da 0,25)
  --tick-dir    tick MNQ: cartelle calendar_date=AAAA-MM-GG/*.parquet (ts UTC, price_ticks)
  --tick-extra  (facoltativo) un unico parquet di tick usato dal 2026-08-02 in poi

Uso: python linearstd2_bo.py --nq-csv ... --mnq-candele ... --tick-dir ... [--tick-extra ...]
Scrive trade.csv nella cartella corrente.
"""
import argparse
from pathlib import Path

import duckdb
import numpy as np
import pandas as pd

N, K = 100, 2.0                       # barre a 15 minuti e numero di deviazioni standard
TP, STOP, BE_TRIGGER, BE_LEVEL = 75.0, 150.0, 50.0, 1.0
COSTO_PUNTI, USD_PUNTO = 1.0, 2.0     # MNQ
EPOCA = pd.Timestamp("1970-01-01")


def minuti(x):
    return (pd.Timestamp(x) - EPOCA) // pd.Timedelta(minutes=1)


def carica_nq(percorso):
    raw = pd.read_csv(percorso, usecols=["Date", "Time", "Open", "High", "Low", "Close"])
    t = pd.to_datetime(raw.Date + " " + raw.Time, format="%d/%m/%Y %H:%M:%S")
    raw["utc"] = t.dt.tz_localize("Europe/London", ambiguous="NaT", nonexistent="NaT").dt.tz_convert("UTC")
    raw = raw.dropna(subset=["utc"]).sort_values("utc").drop_duplicates("utc")
    raw = raw[raw.utc < "2026-01-01"]
    return pd.DataFrame(dict(m=(raw.utc.dt.tz_localize(None) - EPOCA) // pd.Timedelta(minutes=1),
                             o=raw.Open * 4, h=raw.High * 4, l=raw.Low * 4, c=raw.Close * 4)).astype("int64").reset_index(drop=True)


def prepara(B):
    """Segnali (attraversamento della banda), livello d'ingresso, filtro ATR e orario di chiusura."""
    m = B.m.to_numpy()
    o, h, l, c = (B[k].to_numpy(float) / 4 for k in "ohlc")

    # canale: 99 barre 15m chiuse e complete + il prezzo corrente come centesima
    q = m // 15
    g = B.groupby(q)
    barre = pd.DataFrame(dict(c=g.c.last() / 4, n=g.m.count()))
    barre = barre[barre.n >= 15]
    k_of = np.searchsorted(barre.index.to_numpy(), q)   # usa solo barre complete PRIMA del blocco corrente
    k_of[k_of < N - 1] = -1
    y = barre.c.to_numpy()
    M = N - 1
    cs = np.concatenate([[0], np.cumsum(y)])
    css = np.concatenate([[0], np.cumsum(y * y)])
    cxy = np.concatenate([[0], np.cumsum(np.arange(len(y)) * y)])
    kk = np.where(k_of >= 0, k_of, M)
    Sy, Syy = cs[kk] - cs[kk - M], css[kk] - css[kk - M]
    Sxy = (cxy[kk] - cxy[kk - M]) - (kk - M) * Sy
    sx, sxx = N * (N - 1) / 2, (N - 1) * N * (2 * N - 1) / 6
    den = N * sxx - sx * sx
    tutti = np.arange(len(m))

    def canale(p):
        sy, sxy, syy = Sy[tutti] + p, Sxy[tutti] + M * p, Syy[tutti] + p * p
        pendenza = (N * sxy - sx * sy) / den
        medio = (sy - pendenza * sx) / N + pendenza * (N - 1)
        return medio, np.sqrt(np.maximum(syy / N - (sy / N) ** 2, 0))     # sigma del prezzo, popolazione

    def sopra_bassa(p):
        medio, s = canale(p)
        return p - (medio - K * s)

    def sotto_alta(p):
        medio, s = canale(p)
        return (medio + K * s) - p

    def radice(f, a, b):                      # bisezione: f(a) > 0, f(b) <= 0
        lo, hi = a.copy(), b.copy()
        for _ in range(30):
            meta = (lo + hi) / 2
            pos = f(meta) > 0
            lo, hi = np.where(pos, meta, lo), np.where(pos, hi, meta)
        return hi

    prima = np.concatenate([[c[0]], c[:-1]])
    contiguo = (k_of >= 0) & (np.roll(m, 1) == m - 1)
    with np.errstate(all="ignore"):
        tl = contiguo & (sopra_bassa(prima) > 0) & (sopra_bassa(l) <= 0)   # rottura in basso
        ts = contiguo & (sotto_alta(prima) > 0) & (sotto_alta(h) <= 0)     # rottura in alto
        pl, ps = radice(sopra_bassa, prima, l), radice(sotto_alta, prima, h)

    ny = pd.to_datetime(m * 60000, unit="ms", utc=True).tz_convert("America/New_York")
    fine_seduta = np.array([(t.normalize() + pd.Timedelta(days=1 if t.hour >= 17 else 0, hours=17)).tz_convert("UTC").value
                            // 60_000_000_000 for t in ny])

    # ATR(14) a 15 minuti relativo alla sua mediana mobile
    q15 = B.groupby(B.m // 15).agg(h=("h", "max"), l=("l", "min"), c=("c", "last"))
    tr = np.maximum(q15.h - q15.l, np.maximum((q15.h - q15.c.shift()).abs(), (q15.l - q15.c.shift()).abs())) / 4
    atr = tr.rolling(14).mean()
    rel = (atr / atr.rolling(92 * 20, min_periods=92 * 5).median()).to_numpy()
    chiusa = (q15.index.to_numpy() + 1) * 15
    return m, o, h, l, c, tl, ts, pl, ps, fine_seduta, rel, chiusa


class Tick:
    def __init__(self, cartella, extra=None, cambio="2026-08-02"):
        self.cartella, self.extra, self.cambio = Path(cartella), extra and Path(extra), pd.Timestamp(cambio)
        self.con, self.cache = duckdb.connect(), {}

    def giorno(self, d):
        if d not in self.cache:
            sql = None
            if self.extra is None or d < self.cambio:
                cartella = self.cartella / f"calendar_date={d:%Y-%m-%d}"
                if cartella.is_dir():
                    sql = (f"(select ts, price_ticks, filename f, file_row_number r from read_parquet('{cartella.as_posix()}/*.parquet', "
                           "hive_partitioning=false, filename=true, file_row_number=true))")
            else:
                sql = (f"(select ts, price_ticks, 0 f, file_row_number r from read_parquet('{self.extra.as_posix()}', file_row_number=true) "
                       f"where ts >= timestamp '{d:%Y-%m-%d}' and ts < timestamp '{d + pd.Timedelta(days=1):%Y-%m-%d}')")
            if sql is None:
                self.cache[d] = (np.empty(0, np.int64), np.empty(0))
            else:
                z = self.con.execute(f"select epoch_ms(ts) t, price_ticks p from {sql} order by ts, f, r").fetchnumpy()
                self.cache[d] = (np.asarray(z["t"], np.int64), np.asarray(z["p"], np.int64) / 4)
            for k in [k for k in self.cache if k < d - pd.Timedelta(days=3)]:
                del self.cache[k]
        return self.cache[d]


def uscita(v, eseguibile):
    """v = punti a favore in ordine di tempo; eseguibile = True dove il valore e' un prezzo vero (tick o apertura)."""
    def primo(x):
        a = np.flatnonzero(x)
        return int(a[0]) if len(a) else 10 ** 9

    i_tp, i_sl = primo(v >= TP), primo(v <= -STOP)
    a, i_be = primo(v >= BE_TRIGGER), 10 ** 9
    if a < len(v):
        i_be = a + 1 + primo(v[a + 1:] <= BE_LEVEL)
    fuori = min(i_tp, i_sl, i_be)
    if fuori >= len(v):
        return len(v) - 1, float(v[-1]), "orario"
    if fuori == i_tp:
        return fuori, TP, "TP"
    livello = -STOP if fuori == i_sl else BE_LEVEL
    return fuori, float(v[fuori] if eseguibile[fuori] else livello), "stop" if fuori == i_sl else "be"


def operazioni(B, da, a, tick=None):
    m, o, h, l, c, tl, ts, pl, ps, fine_seduta, rel, chiusa = prepara(B)
    libero, righe = 0, []
    for e in np.flatnonzero((tl | ts) & (m >= minuti(da)) & (m < minuti(a))):
        k = np.searchsorted(chiusa, m[e], "right") - 1
        if k < 0 or not rel[k] <= 1.0:
            continue
        lato = -1 if tl[e] else 1                                  # nel verso della rottura
        livello = round(float(pl[e] if tl[e] else ps[e]) * 4) / 4
        tetto = int(fine_seduta[e]) - 15
        if m[e] >= tetto or int(m[e]) * 60000 <= libero:
            continue
        if tick:
            inizio, fine = int(m[e]) * 60000, tetto * 60000
            d = pd.Timestamp(inizio, unit="ms").normalize()
            t, p = tick.giorno(d)
            if pd.Timestamp(fine - 1, unit="ms").normalize() != d:
                t2, p2 = tick.giorno(d + pd.Timedelta(days=1))
                t, p = np.concatenate([t, t2]), np.concatenate([p, p2])
            i, j, z = np.searchsorted(t, inizio), np.searchsorted(t, inizio + 60000), np.searchsorted(t, fine)
            toccato = np.flatnonzero((p[i:j] >= livello) if lato == 1 else (p[i:j] <= livello))
            if not len(toccato) or z - (i + toccato[0]) < 2:
                continue
            f = i + toccato[0]
            v, tempi = lato * (p[f + 1:z] - p[f]), t[f + 1:z]
            idx, punti, esito = uscita(v, np.ones(len(v), bool))
        else:
            z = np.searchsorted(m, tetto, "left")
            if z - e < 2:
                continue
            entrata = max(livello, o[e]) if lato == 1 else min(livello, o[e])
            contro, favore = (l, h) if lato == 1 else (h, l)
            v = lato * (np.column_stack([o[e:z], contro[e:z], favore[e:z]]) - entrata)   # apertura, contro, a favore
            v[0, 0], v[0, 2] = 0.0, 0.0                            # candela d'ingresso: solo il lato contrario
            v = np.append(v.ravel(), lato * (c[z - 1] - entrata))
            vero = np.append(np.tile([True, False, False], z - e), True)
            vero[0] = False
            tempi = np.append(np.repeat(m[e:z] * 60000, 3), m[z - 1] * 60000 + 59999)
            idx, punti, esito = uscita(v, vero)
        libero = int(tempi[idx])
        righe.append((pd.Timestamp(int(m[e]) * 60000, unit="ms"), USD_PUNTO * (punti - COSTO_PUNTI), esito, "tick" if tick else "1m"))
    return pd.DataFrame(righe, columns=["quando", "usd", "esito", "dati"])


def main():
    ap = argparse.ArgumentParser(description="Backtest LINEARSTD2 BO")
    ap.add_argument("--nq-csv", required=True)
    ap.add_argument("--mnq-candele", required=True)
    ap.add_argument("--tick-dir", required=True)
    ap.add_argument("--tick-extra")
    arg = ap.parse_args()

    mnq = pd.read_parquet(arg.mnq_candele).sort_values("m").reset_index(drop=True)
    T = pd.concat([operazioni(carica_nq(arg.nq_csv), "2023-08-01", "2024-09-01"),
                   operazioni(mnq, "2024-09-01", "2026-11-14", Tick(arg.tick_dir, arg.tick_extra))], ignore_index=True)
    T.to_csv("trade.csv", index=False)
    for nome, g in [*T.groupby(T.quando.dt.year), ("totale", T)]:
        x = g.usd
        eq = x.cumsum()
        calo = (eq - eq.cummax().clip(lower=0)).min()
        print(f"{nome}: trade {len(g)}  netto {x.sum():+,.0f} $  calo massimo {calo:,.0f} $  "
              f"profit factor {x[x > 0].sum() / -x[x < 0].sum():.2f}")


if __name__ == "__main__":
    main()
