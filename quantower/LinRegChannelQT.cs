// LinReg StdDev Channel + History + Validation  -  Quantower indicator
//
// - LIVE channel: regressione sulle ultime N barre inclusa la barra in formazione, ridisegnata a ogni tick (REPAINT).
// - Rolling lines (Mid, ±K2σ): valore del canale sull'ultima barra, salvato barra per barra -> NON ridisegna.
// - FIXED channels: fissati alla chiusura della barra di ancoraggio (ogni Step barre oppure ultima barra del giorno).
//   Sono disegnati sulle barre usate per calcolarli (backpaint): dentro il blocco NON erano tradabili.
//   L'informazione utilizzabile è la proiezione tratteggiata, dopo la barra di fissaggio.
// - Validazione OOS: per ogni canale fixed conta, nelle Eval bars successive, la % di chiusure dentro ±1/2/3σ
//   della proiezione. Tabella divisa per R² alto/basso + valore atteso con distribuzione normale.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using TradingPlatform.BusinessLayer;

namespace LinRegChannelQT
{
    public class LinRegChannelQT : Indicator
    {
        // ---------------- inputs ----------------
        [InputParameter("Period", 0, 3, 5000, 1, 0)]
        public int Period = 100;

        [InputParameter("Source price", 1, variants: new object[] {
            "Close", PriceType.Close, "Open", PriceType.Open, "High", PriceType.High, "Low", PriceType.Low,
            "Typical", PriceType.Typical, "Median", PriceType.Median, "Weighted", PriceType.Weighted })]
        public PriceType SourcePrice = PriceType.Close;

        [InputParameter("Sigma mode", 2, variants: new object[] { "Residuals vs regression", 0, "Price vs mean (originale)", 1 })]
        public int SigmaMode = 0;

        [InputParameter("Band 1 σ", 3, 0.0, 10.0, 0.1, 1)] public double K1 = 1.0;
        [InputParameter("Band 2 σ", 4, 0.0, 10.0, 0.1, 1)] public double K2 = 2.0;
        [InputParameter("Band 3 σ", 5, 0.0, 10.0, 0.1, 1)] public double K3 = 3.0;

        [InputParameter("Show live channel (repaint)", 6)] public bool ShowLive = true;
        [InputParameter("Live ray bars", 7, 0, 500, 1, 0)] public int RayBars = 50;

        [InputParameter("Show historical channels", 8)] public bool ShowHistory = true;
        [InputParameter("Anchor", 9, variants: new object[] { "Every Step bars", 0, "Last bar of day (UTC)", 1 })]
        public int AnchorMode = 0;
        [InputParameter("Step bars (0 = Period)", 10, 0, 5000, 1, 0)] public int StepBars = 0;
        [InputParameter("Max historical channels drawn", 11, 1, 1000, 1, 0)] public int MaxHist = 60;
        [InputParameter("Show forward projection", 12)] public bool ShowProjection = true;

        [InputParameter("Projection", 13, variants: new object[] { "Flat (originale)", 0, "Slope", 1 })]
        public int ProjMode = 0;
        [InputParameter("Eval bars (0 = Step/Period)", 14, 0, 5000, 1, 0)] public int EvalBarsIn = 0;
        [InputParameter("R² threshold", 15, 0.0, 1.0, 0.05, 2)] public double R2Thr = 0.5;
        [InputParameter("Pass: % inside band 2", 16, 0.0, 100.0, 1.0, 0)] public double PassPct = 90.0;
        [InputParameter("Show stats table", 17)] public bool ShowStats = true;

        // ---------------- state ----------------
        private class Channel
        {
            public int StartIdx, EndIdx;          // indici assoluti (da inizio storico)
            public double YStart, YEnd, Slope, Sigma, R2;
            public int N, In1, In2, In3;
            public bool Done;
        }

        private readonly object sync = new object();
        private readonly List<Channel> channels = new List<Channel>();
        private int lastProcessed = -1;
        private readonly int[] gN = new int[2];
        private readonly double[] g1 = new double[2], g2 = new double[2], g3 = new double[2];

        private int Step => StepBars > 0 ? StepBars : Period;
        private int EvalBars => EvalBarsIn > 0 ? EvalBarsIn : (AnchorMode == 0 ? Step : Period);

        public LinRegChannelQT() : base()
        {
            Name = "LinReg StdDev Channel + History";
            Description = "Regression channel with residual sigma, historical fixed channels and OOS validation";
            AddLineSeries("Rolling Mid", Color.Gold, 1, LineStyle.Solid);
            AddLineSeries("Rolling +Band2", Color.SteelBlue, 1, LineStyle.Dot);
            AddLineSeries("Rolling -Band2", Color.SteelBlue, 1, LineStyle.Dot);
            SeparateWindow = false;
        }

        protected override void OnInit()
        {
            lock (sync)
            {
                channels.Clear();
                lastProcessed = -1;
                for (int g = 0; g < 2; g++) { gN[g] = 0; g1[g] = g2[g] = g3[g] = 0; }
            }
        }

        // ---------------- helpers ----------------
        private double Src(int absIdx) => HistoricalData[absIdx, SeekOriginHistory.Begin][SourcePrice];
        private DateTime BarTime(int absIdx) => HistoricalData[absIdx, SeekOriginHistory.Begin].TimeLeft;

        // regressione OLS sulle n barre che finiscono in absEnd (x = 0..n-1)
        private bool Regress(int absEnd, out double yStart, out double yEnd, out double slope, out double sigma, out double r2)
        {
            int n = Period;
            yStart = yEnd = slope = sigma = r2 = 0;
            if (absEnd - n + 1 < 0 || absEnd >= Count) return false;
            double sx = n * (n - 1) / 2.0, sxx = (n - 1) * n * (2.0 * n - 1) / 6.0;
            double sy = 0, sxy = 0, syy = 0;
            for (int x = 0; x < n; x++)
            {
                double y = Src(absEnd - n + 1 + x);
                sy += y; sxy += x * y; syy += y * y;
            }
            double den = n * sxx - sx * sx;
            slope = den != 0 ? (n * sxy - sx * sy) / den : 0;
            double icpt = (sy - slope * sx) / n;
            yStart = icpt;
            yEnd = icpt + slope * (n - 1);
            double varY = syy / n - (sy / n) * (sy / n);
            double varRes = (syy - icpt * sy - slope * sxy) / n;
            double v = SigmaMode == 0 ? varRes : varY;
            sigma = v > 0 ? Math.Sqrt(v) : 0;
            r2 = varY > 0 ? Math.Max(0, Math.Min(1, 1 - varRes / varY)) : 0;
            return true;
        }

        private double ProjMid(Channel c, int absIdx) =>
            c.YEnd + (ProjMode == 1 ? c.Slope * (absIdx - c.EndIdx) : 0);

        private bool IsAnchor(int abs)
        {
            if (abs < Period - 1) return false;
            if (AnchorMode == 0) return (abs - (Period - 1)) % Step == 0;
            return BarTime(abs + 1).Date != BarTime(abs).Date;   // abs+1 esiste: processiamo solo barre chiuse
        }

        // barra abs CHIUSA: validazione dei canali attivi, poi eventuale nuovo canale
        private void ProcessClosedBar(int abs)
        {
            double px = Src(abs);
            foreach (var c in channels)
            {
                if (c.Done || abs <= c.EndIdx) continue;
                double mid = ProjMid(c, abs), d = Math.Abs(px - mid);
                c.N++;
                if (d <= K1 * c.Sigma) c.In1++;
                if (d <= K2 * c.Sigma) c.In2++;
                if (d <= K3 * c.Sigma) c.In3++;
                if (c.N >= EvalBars)
                {
                    c.Done = true;
                    int g = c.R2 >= R2Thr ? 0 : 1;
                    gN[g]++;
                    g1[g] += (double)c.In1 / c.N;
                    g2[g] += (double)c.In2 / c.N;
                    g3[g] += (double)c.In3 / c.N;
                }
            }

            if (IsAnchor(abs) && Regress(abs, out double ys, out double ye, out double sl, out double sg, out double r2) && sg > 0)
            {
                channels.Add(new Channel { StartIdx = abs - Period + 1, EndIdx = abs, YStart = ys, YEnd = ye, Slope = sl, Sigma = sg, R2 = r2 });
                // libera memoria: tiene i canali ancora in valutazione + gli ultimi MaxHist
                while (channels.Count > MaxHist && channels[0].Done)
                    channels.RemoveAt(0);
            }
        }

        protected override void OnUpdate(UpdateArgs args)
        {
            int last = Count - 1;
            if (last < 0) return;

            lock (sync)
            {
                // processa tutte le barre chiuse non ancora elaborate (in storico e in realtime)
                for (int abs = lastProcessed + 1; abs <= last - 1; abs++)
                {
                    ProcessClosedBar(abs);
                    lastProcessed = abs;
                }
            }

            // linee rolling (valore della barra corrente, aggiornato tick per tick, fisso a barra chiusa)
            if (Regress(last, out _, out double yEnd, out _, out double sigma, out _))
            {
                SetValue(yEnd, 0);
                SetValue(yEnd + K2 * sigma, 1);
                SetValue(yEnd - K2 * sigma, 2);
            }
        }

        // ---------------- drawing ----------------
        public override void OnPaintChart(PaintChartEventArgs args)
        {
            base.OnPaintChart(args);
            if (CurrentChart == null || Count < Period) return;

            Graphics gr = args.Graphics;
            var conv = CurrentChart.MainWindow.CoordinatesConverter;
            gr.SmoothingMode = SmoothingMode.AntiAlias;
            gr.SetClip(args.Rectangle);

            int last = Count - 1;
            TimeSpan barSpan = last >= 1 ? BarTime(last) - BarTime(last - 1) : TimeSpan.FromMinutes(1);
            float halfBar = CurrentChart.BarsWidth / 2f;

            float X(int absIdx)
            {
                if (absIdx <= last) return (float)conv.GetChartX(BarTime(absIdx)) + halfBar;
                return (float)conv.GetChartX(BarTime(last) + TimeSpan.FromTicks(barSpan.Ticks * (absIdx - last))) + halfBar;
            }
            float Y(double price) => (float)conv.GetChartY(price);

            Color[] cols = { Color.FromArgb(207, 166, 0), Color.FromArgb(184, 75, 242), Color.FromArgb(72, 148, 199), Color.FromArgb(208, 2, 27) };
            double[] ks = { 0, K1, K2, K3 };

            void DrawCh(int x1i, int x2i, double y1, double y2, double sg, int alpha, bool dashedProj, int projBars, Func<int, double> projMid)
            {
                for (int b = 0; b < 4; b++)
                {
                    if (b > 0 && ks[b] <= 0) continue;
                    double off = ks[b] * sg;
                    using (var pen = new Pen(Color.FromArgb(alpha, cols[b]), b == 0 ? 2f : 1f))
                    using (var pp = new Pen(Color.FromArgb(alpha, cols[b]), 1f) { DashStyle = DashStyle.Dash })
                    {
                        for (int s = (b == 0 ? 1 : -1); s <= 1; s += 2)
                        {
                            gr.DrawLine(pen, X(x1i), Y(y1 + s * off), X(x2i), Y(y2 + s * off));
                            if (projBars > 0)
                            {
                                int xe = x2i + projBars;
                                gr.DrawLine(dashedProj ? pp : pen, X(x2i), Y(y2 + s * off), X(xe), Y(projMid(projBars) + s * off));
                            }
                        }
                    }
                }
            }

            lock (sync)
            {
                // canali storici
                if (ShowHistory)
                {
                    int from = Math.Max(0, channels.Count - MaxHist);
                    using (var font = new Font("Segoe UI", 8))
                    {
                        for (int i = from; i < channels.Count; i++)
                        {
                            var c = channels[i];
                            int proj = ShowProjection ? EvalBars : 0;
                            DrawCh(c.StartIdx, c.EndIdx, c.YStart, c.YEnd, c.Sigma, 140, true, proj,
                                   k => c.YEnd + (ProjMode == 1 ? c.Slope * k : 0));
                            string txt = "FIXED R² " + c.R2.ToString("0.00");
                            Color lc = Color.Gray;
                            if (c.Done)
                            {
                                double p2 = (double)c.In2 / c.N;
                                txt += "\nOOS ±" + K1 + "σ " + Pct((double)c.In1 / c.N) + "  ±" + K2 + "σ " + Pct(p2) + "  ±" + K3 + "σ " + Pct((double)c.In3 / c.N);
                                lc = p2 * 100 >= PassPct ? Color.LimeGreen : Color.IndianRed;
                            }
                            else txt += "\nvalidazione in corso...";
                            using (var br = new SolidBrush(lc))
                                gr.DrawString(txt, font, br, X(c.EndIdx) - 60, Y(c.YEnd + K3 * c.Sigma) - 30);
                        }
                    }
                }
            }

            // canale live (repaint)
            if (ShowLive && Regress(last, out double ly1, out double ly2, out double lsl, out double lsg, out double lr2))
            {
                DrawCh(last - Period + 1, last, ly1, ly2, lsg, 255, false, RayBars, k => ly2 + (ProjMode == 1 ? lsl * k : 0));
                using (var font = new Font("Segoe UI", 8, FontStyle.Bold))
                using (var br = new SolidBrush(Color.Orange))
                    gr.DrawString("LIVE (repaint) R² " + lr2.ToString("0.00"), font, br, X(last) - 60, Y(ly2 - K3 * lsg) + 4);
            }

            // tabella statistiche
            if (ShowStats)
            {
                string[,] t;
                lock (sync)
                {
                    int nH = gN[0], nL = gN[1], nA = nH + nL;
                    t = new string[5, 5];
                    t[0, 0] = "OOS inside"; t[0, 1] = "R²≥" + R2Thr.ToString("0.00"); t[0, 2] = "R²<" + R2Thr.ToString("0.00"); t[0, 3] = "All"; t[0, 4] = "Normal";
                    t[1, 0] = "Channels"; t[1, 1] = nH.ToString(); t[1, 2] = nL.ToString(); t[1, 3] = nA.ToString(); t[1, 4] = "";
                    double[][] gs = { g1, g2, g3 };
                    double[] kk = { K1, K2, K3 };
                    for (int r = 0; r < 3; r++)
                    {
                        t[r + 2, 0] = "±" + kk[r] + "σ";
                        t[r + 2, 1] = nH > 0 ? Pct(gs[r][0] / nH) : "-";
                        t[r + 2, 2] = nL > 0 ? Pct(gs[r][1] / nL) : "-";
                        t[r + 2, 3] = nA > 0 ? Pct((gs[r][0] + gs[r][1]) / nA) : "-";
                        t[r + 2, 4] = Pct(Erf(kk[r] / Math.Sqrt(2)));
                    }
                }
                using (var font = new Font("Consolas", 9))
                using (var bg = new SolidBrush(Color.FromArgb(200, 20, 20, 20)))
                using (var fg = new SolidBrush(Color.White))
                {
                    float cw = 80, rh = 16;
                    float x0 = args.Rectangle.Right - 5 * cw - 10, y0 = args.Rectangle.Top + 10;
                    gr.FillRectangle(bg, x0 - 4, y0 - 4, 5 * cw + 8, 5 * rh + 8);
                    for (int r = 0; r < 5; r++)
                        for (int c = 0; c < 5; c++)
                            gr.DrawString(t[r, c], font, fg, x0 + c * cw, y0 + r * rh);
                }
            }
        }

        private static string Pct(double x) => double.IsNaN(x) ? "-" : (x * 100).ToString("0") + "%";

        // erf (Abramowitz-Stegun 7.1.26)
        private static double Erf(double z)
        {
            double t = 1.0 / (1.0 + 0.3275911 * z);
            return 1.0 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-z * z);
        }
    }
}
