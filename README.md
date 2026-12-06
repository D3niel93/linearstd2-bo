# LINEARSTD2 BO

Breakout del canale di regressione lineare su MNQ. **Risultati simulati (backtest), non operazioni reali.**

## Regole

- Strumento: MNQ (2 $ a punto), 1 contratto, una posizione alla volta.
- Canale: regressione lineare sulle chiusure a 15 minuti, 100 barre (l'ultima è il prezzo corrente), bande a 2 deviazioni standard del prezzo (popolazione).
- Segnale: il minuto precedente chiude dentro le bande e il minuto corrente ne attraversa una. Si entra **nel verso della rottura**.
- Filtro: ATR(14) a 15 minuti dell'ultima barra chiusa / mediana mobile di 1.840 barre (minimo 460) <= 1,00.
- Uscite: take profit 75 punti; stop 150 punti; dopo +50 punti lo stop va a ingresso + 1 punto.
- Chiusura 15 minuti prima delle 17:00 di New York (22:45 italiane; 21:45 nelle settimane con ora legale sfasata). Nessun ingresso negli ultimi 15 minuti.
- Costi: 2 $ andata e ritorno.

## Risultati (1 MNQ, agosto 2023 - 13 novembre 2026)

| Periodo | Trade | Netto $ | Calo massimo $ | Profit factor |
|---|---|---|---|---|
| 2023 (da agosto) | 32 | +1.000 | -321 | 1,70 |
| 2024 | 92 | +2.544 | -628 | 1,48 |
| 2025 | 121 | +3.340 | -758 | 1,52 |
| 2026 (fino al 13/11) | 125 | +3.282 | -1.060 | 1,52 |
| **Totale** | **370** | **+10.166** | **-1.060** | **1,52** |

Il calo massimo è calcolato a trade chiusi.

![Equity](report/LINEARSTD2_BO_equity.png)

## Limiti (leggere prima dei numeri)

- La regola esce da una ricerca con molte varianti, senza correzione per test multipli: le statistiche sono gonfiate dalla selezione.
- Verso della rottura e filtro ATR: scelti su agosto 2024 - dicembre 2025.
- Agosto 2023 - luglio 2024 non è servito a scegliere i parametri, ma non è vergine: era già stato calcolato durante la ricerca.
- Non modellati: spread, latenza, coda sull'ordine limit del take profit.
- Serve una verifica in avanti a regole congelate.

## Contenuto

- `linearstd2_bo.py`: backtest autonomo.
- `report/`: report PDF, grafico ed elenco dei 370 trade.
- `quantower/`: indicatore del canale per Quantower. È **solo un indicatore**, non apre operazioni e non applica filtro ATR né uscite. Per vedere le bande della strategia impostare timeframe 15m, Period 100, Band 2 = 2, Sigma mode = "Price vs mean".

## Dati ed esecuzione

I dati di mercato non sono inclusi.

- Agosto 2023 - agosto 2024: candele NQ a 1 minuto. Dentro la candela: apertura, poi estremo contrario, poi estremo a favore.
- Da settembre 2024: tick MNQ per ingresso e uscite, candele MNQ a 1 minuto per il segnale.
- Contratto principale giorno per giorno, serie non aggiustata ai rollover.

Il formato dei file è descritto in testa allo script.

```
pip install -r requirements.txt
python linearstd2_bo.py --nq-csv NQ_1m.csv --mnq-candele MNQ_1m.parquet --tick-dir tick/ [--tick-extra tick_recenti.parquet]
```
