// AddPigments - separa o imagine RGB pe pigmentii lui Dan (CMYK si oricati pigmenti in plus)
// si scrie un document Photoshop Multichannel, cate un canal spot pentru fiecare pigment.
//
// Pornit de scriptul "Add Pigments.jsx" din Photoshop: scriptul salveaza imaginea activa ca TIFF RGB
// in %USERPROFILE%\.addpigments\in.tif si scrie request.txt; programul cere culorile, calculeaza,
// scrie out.psd si result.txt; scriptul deschide out.psd ca document nou.
//
// MODELUL (acelasi cu previzualizarea Photoshop pentru canale spot cu Solidity 0):
// un pigment cu culoarea c (0..1, fata de hartie) asternut in proportia v lasa sa treaca, pe fiecare
// canal R, G, B, factorul 1 - v(1 - c); straturile se inmultesc. In logaritm (densitate) se aduna.
// Pentru fiecare culoare RGB a imaginii se cauta proportiile v (0..1) care refac culoarea; cand mai
// multe combinatii o refac, decide "Use" al fiecarui pigment (cat de usor e folosit).
// Calculul se face o data pe o grila 33x33x33 de culori, apoi fiecare pixel se interpoleaza.
//
// Compilare: build.bat (compilatorul C# din Windows, fara nimic instalat). C# 5.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AddPigments
{
    // ------------------------------------------------------------------ pigmenti
    public class Ink
    {
        public string Name;
        public int R, G, B;
        public int Use;     // 0 = only where needed, 1 = balanced, 2 = preferred
        public Ink(string name, int r, int g, int b, int use) { Name = name; R = r; G = g; B = b; Use = use; }
    }

    public class Settings
    {
        public List<Ink> Inks = new List<Ink>();
        public int PaperR = 255, PaperG = 255, PaperB = 255;
        // partea neutra a culorilor trecuta in negru: 0 = nu, 1 = doar tonurile deschise, 2 = toata imaginea
        public int Gcr = 0, GcrAmount = 100, GcrFrom = 60;
        // modelul de suprapunere: ca previzualizarea Photoshop (Spot Dot Gain din Color Settings) sau straturi simple
        public bool PsModel = true;
        public int DotGain = 20;

        public static string Folder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".addpigments"); }
        }
        static string FilePath { get { return Path.Combine(Folder, "settings.txt"); } }

        public static Settings Defaults()
        {
            Settings s = new Settings();
            s.Inks.AddRange(StandardCmyk());
            return s;
        }

        // CMYK-ul standard din Photoshop (U.S. Web Coated (SWOP) v2), culorile pline in sRGB; ordinea K, Y, M, C
        public static List<Ink> StandardCmyk()
        {
            List<Ink> l = new List<Ink>();
            l.Add(new Ink("Black", 35, 31, 32, 1));
            l.Add(new Ink("Yellow", 255, 242, 0, 1));
            l.Add(new Ink("Magenta", 236, 0, 140, 1));
            l.Add(new Ink("Cyan", 0, 174, 239, 1));
            return l;
        }

        public static Settings Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return Defaults();
                Settings s = new Settings();
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] p = line.Split('\t');
                    if (p[0] == "paper" && p.Length >= 4) { s.PaperR = int.Parse(p[1]); s.PaperG = int.Parse(p[2]); s.PaperB = int.Parse(p[3]); }
                    else if (p[0] == "model" && p.Length >= 3) { s.PsModel = p[1] != "multiply"; s.DotGain = int.Parse(p[2]); }
                    else if (p[0] == "gcr" && p.Length >= 4) { s.Gcr = int.Parse(p[1]); s.GcrAmount = int.Parse(p[2]); s.GcrFrom = int.Parse(p[3]); }
                    else if (p[0] == "ink" && p.Length >= 6) s.Inks.Add(new Ink(p[1], int.Parse(p[2]), int.Parse(p[3]), int.Parse(p[4]), int.Parse(p[5])));
                }
                if (s.Inks.Count == 0) return Defaults();
                return s;
            }
            catch { return Defaults(); }
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                StringBuilder sb = new StringBuilder();
                sb.Append("paper\t").Append(PaperR).Append('\t').Append(PaperG).Append('\t').Append(PaperB).Append('\n');
                sb.Append("model\t").Append(PsModel ? "photoshop" : "multiply").Append('\t').Append(DotGain).Append('\n');
                sb.Append("gcr\t").Append(Gcr).Append('\t').Append(GcrAmount).Append('\t').Append(GcrFrom).Append('\n');
                foreach (Ink k in Inks)
                    sb.Append("ink\t").Append(k.Name.Replace('\t', ' ')).Append('\t').Append(k.R).Append('\t').Append(k.G).Append('\t').Append(k.B).Append('\t').Append(k.Use).Append('\n');
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ calculul
    public class Separator
    {
        public const int G = 33;            // noduri pe fiecare axa a grilei
        const double Fit = 1.0;             // greutatea potrivirii culorii
        const double Mu = 1e-6;             // greutatea preferintelor (mica: decide doar intre solutii la fel de bune)
        const double Eps = 0.5;             // termen patratic: solutii unice si treceri line
        const double MinC = 0.002;          // culoarea cea mai inchisa luata in calcul (densitate ~2,7)

        // Modelul de suprapunere, la fel ca previzualizarea canalelor spot din Photoshop (masurat in CS6, Color
        // Settings: Spot Dot Gain 20 %, potrivire la 0,01 niveluri): fiecare canal trece prin curba de crestere
        // a punctului D(v) = 1 - (1 - v)^Gp (20 %: 50 % -> 70 %), apoi straturile se inmultesc in lumina liniara (sRGB):
        //   lin(rezultat) = produs (1 - D(v_i) * (1 - lin(c_i))).
        // Printurile lui Dan, cu curbele lui de corectie, ies apropiate de previzualizarea asta.
        // Modelul vechi (straturi transparente in valori codate, fara crestere): psModel = false.
        readonly bool psModel;
        readonly double Gp;

        readonly int n;
        readonly double[,] a;               // a[i,b] = absorbtia: 1 - lin(c) (modelul Photoshop) sau 1 - c
        readonly double[] w;                // costul liniar al fiecarui pigment
        readonly bool[] main;               // pigmentii care nu sunt "Only where needed": din ei se face negrul
        public float[] Lut;                 // [((r*G)+g)*G+b]*n + i
        public bool Trace;

        // griurile din negru singur, cu tenta lui (de ex. Pt/Pd): fara C, M, Y de corectie, care in tonurile
        // deschise vireaza vizibil cand densitatea straturilor variaza
        readonly int kIdx = -1;             // pigmentul folosit ca negru: cel mai inchis si mai neutru
        readonly int gcrMode;               // 0 = nu, 1 = doar tonurile deschise, 2 = toata imaginea
        readonly double gcrAmount, gcrFrom;
        const double GcrFade = 0.20;        // sub pragul de luminozitate efectul scade la zero pe 20 %
        const double BlackCost = 0.2;       // costul negrului fata de ceilalti pigmenti
        public string BlackName;

        public Separator(Settings s)
        {
            n = s.Inks.Count;
            a = new double[n, 3];
            w = new double[n];
            main = new bool[n];
            psModel = s.PsModel;
            double gain = Math.Max(0, Math.Min(45, s.DotGain)) / 100.0;
            Gp = Math.Log(0.5 - gain) / Math.Log(0.5);
            double[] paper = { Math.Max(1, s.PaperR), Math.Max(1, s.PaperG), Math.Max(1, s.PaperB) };
            for (int i = 0; i < n; i++)
            {
                Ink k = s.Inks[i];
                int[] rgb = { k.R, k.G, k.B };
                double dsum = 0;
                for (int b = 0; b < 3; b++)
                {
                    double c = Math.Min(1.0, Math.Max(MinC, rgb[b] / paper[b]));
                    a[i, b] = psModel ? 1 - Math.Min(1.0, Math.Max(Lin(MinC), Lin(rgb[b] / 255.0) / Lin(paper[b] / 255.0))) : 1 - c;
                    dsum += -Math.Log(c);
                }
                if (dsum < 0.02) throw new Exception("The pigment \"" + k.Name + "\" is as light as the paper.");
                double f = k.Use == 0 ? 1.4 : k.Use == 2 ? 0.7 : 1.0;
                w[i] = f * dsum;
                main[i] = k.Use != 0;
            }
            gcrMode = s.Gcr;
            gcrAmount = Math.Max(0, Math.Min(100, s.GcrAmount)) / 100.0;
            gcrFrom = Math.Max(0, Math.Min(100, s.GcrFrom)) / 100.0;
            // negrul: absoarbe mult (minimul pe canale) si la fel pe toate canalele
            double bestScore = 0.3;
            for (int i = 0; i < n; i++)
            {
                double mn = Math.Min(a[i, 0], Math.Min(a[i, 1], a[i, 2])), mx = Math.Max(a[i, 0], Math.Max(a[i, 1], a[i, 2]));
                double score = mn - (mx - mn);
                if (score > bestScore) { bestScore = score; kIdx = i; }
            }
            if (kIdx >= 0)
            {
                BlackName = s.Inks[kIdx].Name;
                // In lumina liniara umbrele adanci se pot face din multe amestecuri aproape la fel de "ieftine";
                // fara o preferinta clara, reteta sare de la un nod la altul si interpolarea strica culorile.
                // Negrul (Pt/Pd la Dan, stabil) e deci mult mai ieftin: umbrele merg pe un singur drum,
                // intai negrul plin, apoi ceilalti.
                if (psModel && main[kIdx]) w[kIdx] *= BlackCost;
            }
            else if (gcrMode != 0 && gcrAmount > 0) throw new Exception("No pigment is dark and neutral enough to be used as the black.");
            if (gcrMode == 0 || gcrAmount <= 0) gcrMode = 0;
        }

        static double Lum(double r, double g, double b) { return 0.2126 * r + 0.7152 * g + 0.0722 * b; }

        // sRGB: valoare codata <-> lumina liniara
        public static double Lin(double e) { return e <= 0.04045 ? e / 12.92 : Math.Pow((e + 0.055) / 1.055, 2.4); }
        public static double Enc(double l) { return l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055; }
        static double DEnc(double l) { return l <= 0.0031308 ? 12.92 : 1.055 / 2.4 * Math.Pow(l, 1 / 2.4 - 1); }

        // Calculul se face pe acoperirea efectiva u = D(v) (dupa cresterea punctului): suprapunerea e atunci
        // liniara in fiecare pigment si calculul converge si langa acoperirea plina, unde D e aproape plata.
        // Valoarea canalului din document: v = D^-1(u).
        public double ToChannel(double u) { u = Math.Max(0, Math.Min(1, u)); return psModel ? 1 - Math.Pow(1 - u, 1 / Gp) : u; }
        // din produsul straturilor in valoarea RGB codata
        double Out(double p) { return psModel ? Enc(p) : p; }
        double DOut(double p) { return psModel ? DEnc(p) : 1; }

        // Culoarea pe care o urmarim pentru un pixel (0..1): punctul de negru, apoi, unde e cazul, tenta negrului:
        // un gri devine exact culoarea negrului singur la aceeasi luminozitate, iar celelalte culori de acolo
        // primesc aceeasi tenta (ca sa ramana in acord cu griurile).
        public void Target(double r, double g, double b, double[] t)
        {
            double wgt = GcrWeight(r, g, b);
            // numai culorile apropiate de gri: efectul scade la zero pana la o saturatie de 30 %
            double chroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
            double x = Math.Min(1.0, chroma / 0.30);
            wgt *= 1 - x * x * (3 - 2 * x);
            t[0] = MapBlack(r); t[1] = MapBlack(g); t[2] = MapBlack(b);
            if (wgt <= 0) return;
            // negrul singur la aceeasi luminozitate: acoperirea d prin injumatatire
            double L = Lum(t[0], t[1], t[2]);
            double lo = 0, hi = 1;
            double[] kc = new double[3];
            for (int it = 0; it < 40; it++)
            {
                double d = (lo + hi) / 2;
                for (int c = 0; c < 3; c++) kc[c] = Out(1 - d * a[kIdx, c]);
                if (Lum(kc[0], kc[1], kc[2]) > L) lo = d; else hi = d;
            }
            for (int c = 0; c < 3; c++) kc[c] = Out(1 - lo * a[kIdx, c]);
            double den = Lum(kc[0], kc[1], kc[2]);
            if (den <= 1e-6) return;
            for (int c = 0; c < 3; c++)
            {
                double ratio = kc[c] / den;
                t[c] = Math.Max(0.0, Math.Min(1.0, t[c] * (1 + wgt * (ratio - 1))));
            }
        }

        // cat din tenta negrului se primeste, dupa luminozitatea culorii originale (0..1)
        public double GcrWeight(double r, double g, double b)
        {
            if (kIdx < 0 || gcrMode == 0) return 0;
            if (gcrMode == 2) return gcrAmount;
            double L = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            double x = (L - (gcrFrom - GcrFade)) / GcrFade;
            if (x <= 0) return 0;
            if (x >= 1) return gcrAmount;
            return gcrAmount * x * x * (3 - 2 * x);
        }

        // culoarea normalizata a pigmentului (fata de hartie), 0..1, pentru documentul Photoshop. In modelul
        // Photoshop impartirea se face in lumina liniara: peste canalul "Paper" (culoarea hartiei, plin)
        // pigmentul la plin apare exact cu culoarea scanata.
        public static double[] InkColor(Settings s, Ink k)
        {
            int[] paper = { Math.Max(1, s.PaperR), Math.Max(1, s.PaperG), Math.Max(1, s.PaperB) };
            int[] rgb = { k.R, k.G, k.B };
            double[] c = new double[3];
            for (int b = 0; b < 3; b++)
                c[b] = s.PsModel ? Enc(Math.Min(1.0, Lin(rgb[b] / 255.0) / Lin(paper[b] / 255.0)))
                                 : Math.Min(1.0, rgb[b] / (double)paper[b]);
            return c;
        }

        public static double[] PaperColor(Settings s) { return new double[] { s.PaperR / 255.0, s.PaperG / 255.0, s.PaperB / 255.0 }; }

        // culoarea obtinuta din proportiile v (modelul de suprapunere), 0..1
        public void Forward(double[] v, double[] outRgb)
        {
            for (int b = 0; b < 3; b++)
            {
                double t = 1;
                for (int i = 0; i < n; i++) t *= 1 - v[i] * a[i, b];
                outRgb[b] = Out(t);
            }
        }

        double Energy(double[] v, double[] lt)
        {
            double e = 0;
            for (int b = 0; b < 3; b++)
            {
                double p = 1;
                for (int i = 0; i < n; i++) p *= 1 - v[i] * a[i, b];
                double r = Out(p) - lt[b];
                e += Fit * r * r;
            }
            for (int i = 0; i < n; i++) e += Mu * (w[i] * v[i] + Eps * v[i] * v[i]);
            return e;
        }

        // Suprapunerea nu e convexa: pornind dintr-un singur loc, calculul poate ramane intr-o "vale"
        // (de ex. magenta + galben, desi rosul adaugat ar reda culoarea exact). Pornim deci din solutia
        // vecinului, de la zero si cu fiecare pigment pe rand la plin, si pastram cea mai buna solutie
        // (solutia vecinului castiga la egalitate, ca trecerile sa ramana line).
        public double SolveNode(double[] target, double[] v)
        {
            double[] best = (double[])v.Clone();
            double eBest = SolveFrom(target, best);
            double[] tryV = new double[n];
            for (int s = -1; s < n; s++)
            {
                for (int i = 0; i < n; i++) tryV[i] = 0;
                if (s >= 0) tryV[s] = 1;
                double e = SolveFrom(target, tryV);
                if (Trace) Console.WriteLine("start " + s + " e " + e.ToString("0.000000000") + " v " + string.Join(",", Array.ConvertAll(tryV, x => x.ToString("0.000"))));
                if (e < eBest - 1e-9) { eBest = e; Array.Copy(tryV, best, n); }
            }
            Array.Copy(best, v, n);
            return eBest;
        }

        // Newton proiectat (Gauss-Newton cu limite 0..1), pornind din v; intoarce energia finala
        double SolveFrom(double[] target, double[] v)
        {
            double[] lt = new double[3];
            // diferenta se masoara in valorile RGB (codate gamma, cum le vede ochiul), nu in densitate:
            // altfel o culoare imposibila (G = B = 0) ar trage totul spre negru
            for (int b = 0; b < 3; b++) lt[b] = Math.Min(1.0, Math.Max(0.0, target[b]));
            double[,] J = new double[3, n];
            double[] r = new double[3];
            double[] g = new double[n];
            double[,] H = new double[n, n];
            bool[] free = new bool[n];
            double[] d = new double[n];
            double[] vt = new double[n];
            double e = Energy(v, lt);
            for (int it = 0; it < 80; it++)
            {
                for (int b = 0; b < 3; b++)
                {
                    double p = 1;
                    for (int i = 0; i < n; i++) p *= 1 - v[i] * a[i, b];
                    double dout = DOut(p);
                    for (int i = 0; i < n; i++) J[b, i] = -dout * a[i, b] * p / (1 - v[i] * a[i, b]);
                    r[b] = Out(p) - lt[b];
                }
                for (int i = 0; i < n; i++)
                {
                    double gi = 0;
                    for (int b = 0; b < 3; b++) gi += 2 * Fit * J[b, i] * r[b];
                    g[i] = gi + Mu * (w[i] + 2 * Eps * v[i]);
                    for (int j = 0; j < n; j++)
                    {
                        double h = 0;
                        for (int b = 0; b < 3; b++) h += 2 * Fit * J[b, i] * J[b, j];
                        H[i, j] = h + (i == j ? 2 * Mu * Eps : 0);
                    }
                    free[i] = !((v[i] <= 0 && g[i] > 0) || (v[i] >= 1 && g[i] < 0));
                }
                if (!SolveFree(H, g, free, d)) break;
                double alpha = 1, en = e;
                bool moved = false;
                for (int ls = 0; ls < 30; ls++)
                {
                    for (int i = 0; i < n; i++) vt[i] = Math.Min(1.0, Math.Max(0.0, v[i] + alpha * d[i]));
                    en = Energy(vt, lt);
                    if (en < e) { moved = true; break; }
                    alpha *= 0.5;
                }
                if (Trace) Console.WriteLine("it " + it + " e " + e.ToString("0.000000") + " -> " + en.ToString("0.000000") + " alpha " + alpha + " moved " + moved + " d " + string.Join(",", Array.ConvertAll(d, x => x.ToString("0.000"))));
                if (!moved) break;
                double step = 0;
                for (int i = 0; i < n; i++) { step = Math.Max(step, Math.Abs(vt[i] - v[i])); v[i] = vt[i]; }
                double de = e - en;
                e = en;
                if (step < 1e-7 || de < 1e-15) break;
            }
            return e;
        }

        // rezolva H_FF d_F = -g_F (Cholesky); d = 0 pe variabilele blocate la limita
        bool SolveFree(double[,] H, double[] g, bool[] free, double[] d)
        {
            List<int> idx = new List<int>();
            for (int i = 0; i < n; i++) { d[i] = 0; if (free[i]) idx.Add(i); }
            int m = idx.Count;
            if (m == 0) return false;
            double[,] L = new double[m, m];
            for (int p = 0; p < m; p++)
                for (int q = 0; q <= p; q++)
                {
                    double s = H[idx[p], idx[q]];
                    for (int k = 0; k < q; k++) s -= L[p, k] * L[q, k];
                    if (p == q) { if (s <= 1e-18) s = 1e-18; L[p, p] = Math.Sqrt(s); }
                    else L[p, q] = s / L[q, q];
                }
            double[] y = new double[m];
            for (int p = 0; p < m; p++)
            {
                double s = -g[idx[p]];
                for (int k = 0; k < p; k++) s -= L[p, k] * y[k];
                y[p] = s / L[p, p];
            }
            for (int p = m - 1; p >= 0; p--)
            {
                double s = y[p];
                for (int k = p + 1; k < m; k++) s -= L[k, p] * d[idx[k]];
                d[idx[p]] = s / L[p, p];
            }
            return true;
        }

        // Grila: fiecare felie (o valoare a rosului) se calculeaza separat, pe toate nucleele procesorului;
        // in felie nodurile sunt parcurse in serpentina, fiecare pornind din solutia vecinului.
        // Rezultatul nu depinde de numarul de nuclee.
        public void BuildLut(Action<int> progress)
        {
            Lut = new float[G * G * G * n];
            double bp = BlackPoint;          // calculat o data, inainte de firele paralele
            int done = 0;
            ParallelOptions po = new ParallelOptions();
            po.MaxDegreeOfParallelism = Environment.ProcessorCount;
            Parallel.For(0, G, po, delegate(int ri)
            {
                double[] v = new double[n];
                double[] t = new double[3];
                for (int gj = 0; gj < G; gj++)
                {
                    for (int bk = 0; bk < G; bk++)
                    {
                        int bb = (gj % 2 == 0) ? bk : G - 1 - bk;
                        t[0] = ri / (double)(G - 1); t[1] = gj / (double)(G - 1); t[2] = bb / (double)(G - 1);
                        Target(t[0], t[1], t[2], t);
                        SolveNode(t, v);
                        int o = ((ri * G + gj) * G + bb) * n;
                        for (int i = 0; i < n; i++) Lut[o + i] = (float)v[i];
                    }
                }
                int d = Interlocked.Increment(ref done);
                if (progress != null) progress(d * 100 / G);
            });
        }

        // proportiile pentru o culoare (0..1 pe fiecare canal), prin interpolare triliniara in grila
        public void Lookup(double r, double g, double b, double[] v)
        {
            double x = r * (G - 1), y = g * (G - 1), z = b * (G - 1);
            int x0 = Math.Min(G - 2, (int)x), y0 = Math.Min(G - 2, (int)y), z0 = Math.Min(G - 2, (int)z);
            double fx = x - x0, fy = y - y0, fz = z - z0;
            for (int i = 0; i < n; i++) v[i] = 0;
            for (int c = 0; c < 8; c++)
            {
                int dx = c & 1, dy = (c >> 1) & 1, dz = (c >> 2) & 1;
                double wgt = (dx == 1 ? fx : 1 - fx) * (dy == 1 ? fy : 1 - fy) * (dz == 1 ? fz : 1 - fz);
                if (wgt == 0) continue;
                int o = (((x0 + dx) * G + (y0 + dy)) * G + (z0 + dz)) * n;
                for (int i = 0; i < n; i++) v[i] += wgt * Lut[o + i];
            }
        }

        public int Count { get { return n; } }

        // Compensarea punctului de negru: negrul imaginii devine cel mai inchis gri neutru pe care il dau
        // pigmentii pusi toti la plin (canalul cel mai putin acoperit hotaraste); tonurile se strang
        // proportional. Altfel umbrele mai adanci decat pot face pigmentii ar fi "intunecate" cu orice
        // pigment, si ar capata o tenta (de ex. rosie, de la un rosu adaugat).
        double black = -1;
        public double BlackPoint
        {
            get
            {
                if (black < 0)
                {
                    // din pigmentii de baza; daca toti sunt "Only where needed", din toti
                    bool any = false;
                    for (int i = 0; i < n; i++) any |= main[i];
                    black = 0;
                    for (int b = 0; b < 3; b++)
                    {
                        double p = 1;
                        for (int i = 0; i < n; i++) if (main[i] || !any) p *= 1 - a[i, b];
                        black = Math.Max(black, Out(p));
                    }
                }
                return black;
            }
        }
        public double MapBlack(double t) { double k = BlackPoint; return k + t * (1 - k); }
    }

    // ------------------------------------------------------------------ TIFF RGB necomprimat (8 sau 16 biti)
    public class RgbImage
    {
        public int Width, Height;
        public ushort[] Px;     // R,G,B intercalate, 0..65535

        public static RgbImage ReadTiff(string path)
        {
            byte[] f = File.ReadAllBytes(path);
            bool le = f[0] == 'I';
            Func<int, int> u16 = delegate(int p) { return le ? f[p] | (f[p + 1] << 8) : (f[p] << 8) | f[p + 1]; };
            Func<int, long> u32 = delegate(int p) { return le ? (uint)(f[p] | (f[p + 1] << 8) | (f[p + 2] << 16) | (f[p + 3] << 24)) : (uint)((f[p] << 24) | (f[p + 1] << 16) | (f[p + 2] << 8) | f[p + 3]); };
            if (u16(2) != 42) throw new Exception("Not a TIFF file.");
            int ifd = (int)u32(4);
            int count = u16(ifd);
            int width = 0, height = 0, bits = 8, comp = 1, spp = 1, planar = 1, photo = 2;
            long[] offs = null, sizes = null;
            for (int e = 0; e < count; e++)
            {
                int p = ifd + 2 + e * 12;
                int tag = u16(p), type = u16(p + 2);
                int cnt = (int)u32(p + 4);
                int tsize = type == 3 ? 2 : type == 4 ? 4 : 1;
                int vp = cnt * tsize <= 4 ? p + 8 : (int)u32(p + 8);
                Func<int, long> val = delegate(int k) { return type == 3 ? u16(vp + 2 * k) : type == 4 ? u32(vp + 4 * k) : f[vp + k]; };
                switch (tag)
                {
                    case 256: width = (int)val(0); break;
                    case 257: height = (int)val(0); break;
                    case 258: bits = (int)val(0); break;
                    case 259: comp = (int)val(0); break;
                    case 262: photo = (int)val(0); break;
                    case 277: spp = (int)val(0); break;
                    case 284: planar = (int)val(0); break;
                    case 273: offs = new long[cnt]; for (int k = 0; k < cnt; k++) offs[k] = val(k); break;
                    case 279: sizes = new long[cnt]; for (int k = 0; k < cnt; k++) sizes[k] = val(k); break;
                }
            }
            if (comp != 1) throw new Exception("The TIFF is compressed; the script saves it uncompressed.");
            if (photo != 2 || spp < 3 || planar != 1) throw new Exception("The TIFF is not an RGB image.");
            if (bits != 8 && bits != 16) throw new Exception("Only 8 or 16 bit images.");
            int bps = bits / 8;
            long rowBytes = (long)width * spp * bps;
            byte[] data = new byte[rowBytes * height];
            long pos = 0;
            for (int s = 0; s < offs.Length && pos < data.Length; s++)
            {
                long len = Math.Min(sizes[s], data.Length - pos);
                Array.Copy(f, offs[s], data, pos, len);
                pos += len;
            }
            RgbImage img = new RgbImage();
            img.Width = width; img.Height = height;
            img.Px = new ushort[(long)width * height * 3];
            long q = 0;
            for (long i = 0; i < (long)width * height; i++)
            {
                long src = i * spp * bps;
                for (int c = 0; c < 3; c++)
                {
                    long sp = src + c * bps;
                    int v = bps == 1 ? data[sp] * 257 : (le ? data[sp] | (data[sp + 1] << 8) : (data[sp] << 8) | data[sp + 1]);
                    img.Px[q++] = (ushort)v;
                }
            }
            return img;
        }

        // pentru teste: TIFF RGB pe 16 biti, Intel, necomprimat
        public void WriteTiff(string path)
        {
            using (BinaryWriter w = new BinaryWriter(File.Create(path)))
            {
                int dataLen = Width * Height * 6;
                w.Write((byte)'I'); w.Write((byte)'I'); w.Write((ushort)42); w.Write((uint)8);
                ushort[,] tags = null;
                int nTags = 10;
                long ifdEnd = 8 + 2 + nTags * 12 + 4;
                long bpsOff = ifdEnd, dataOff = ifdEnd + 6;
                w.Write((ushort)nTags);
                Action<ushort, ushort, uint, uint> tag = delegate(ushort t, ushort ty, uint c, uint v) { w.Write(t); w.Write(ty); w.Write(c); w.Write(v); };
                tag(256, 4, 1, (uint)Width);
                tag(257, 4, 1, (uint)Height);
                tag(258, 3, 3, (uint)bpsOff);
                tag(259, 3, 1, 1);
                tag(262, 3, 1, 2);
                tag(273, 4, 1, (uint)dataOff);
                tag(277, 3, 1, 3);
                tag(278, 4, 1, (uint)Height);
                tag(279, 4, 1, (uint)dataLen);
                tag(284, 3, 1, 1);
                w.Write((uint)0);
                w.Write((ushort)16); w.Write((ushort)16); w.Write((ushort)16);
                foreach (ushort v in Px) w.Write(v);
                if (tags != null) { }
            }
        }
    }

    // ------------------------------------------------------------------ PSD Multichannel cu canale spot
    public static class PsdWriter
    {
        static void U16(Stream s, int v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
        static void U32(Stream s, long v) { s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }

        static byte[] Resource(int id, byte[] data)
        {
            MemoryStream m = new MemoryStream();
            m.Write(Encoding.ASCII.GetBytes("8BIM"), 0, 4);
            U16(m, id);
            U16(m, 0);                       // nume gol (pascal, completat la par)
            U32(m, data.Length);
            m.Write(data, 0, data.Length);
            if (data.Length % 2 == 1) m.WriteByte(0);
            return m.ToArray();
        }

        // channels[i] = canalul i, 0 = pigment plin ... 65535 = fara pigment (cum le arata Photoshop)
        public static void Write(string path, int width, int height, string[] names, double[][] colors, ushort[][] channels)
        {
            int n = names.Length;
            using (FileStream s = File.Create(path))
            {
                s.Write(Encoding.ASCII.GetBytes("8BPS"), 0, 4);
                U16(s, 1);
                s.Write(new byte[6], 0, 6);
                U16(s, n);
                U32(s, height);
                U32(s, width);
                U16(s, 16);
                U16(s, 7);                   // Multichannel
                U32(s, 0);                   // color mode data

                // numele canalelor (1006, pascal) si (1045, unicode)
                MemoryStream nm = new MemoryStream();
                MemoryStream un = new MemoryStream();
                foreach (string name in names)
                {
                    byte[] b = Encoding.GetEncoding(1252).GetBytes(name.Length > 63 ? name.Substring(0, 63) : name);
                    nm.WriteByte((byte)b.Length); nm.Write(b, 0, b.Length);
                    U32(un, name.Length + 1);
                    foreach (char ch in name) U16(un, ch);
                    U16(un, 0);
                }
                // culorile si soliditatea (1077: versiune 1, apoi 13 octeti pe canal; 1007: vechiul format, 14 octeti)
                MemoryStream di = new MemoryStream();
                MemoryStream d7 = new MemoryStream();
                U32(di, 1);
                for (int i = 0; i < n; i++)
                {
                    foreach (MemoryStream m in new MemoryStream[] { di, d7 })
                    {
                        U16(m, 0);           // spatiu de culoare RGB
                        for (int c = 0; c < 3; c++) U16(m, (int)Math.Round(Math.Max(0, Math.Min(1, colors[i][c])) * 65535));
                        U16(m, 0);
                        U16(m, 0);           // Solidity 0 %: pigment transparent (straturile se inmultesc)
                        m.WriteByte(2);      // canal spot
                    }
                    d7.WriteByte(0);
                }
                MemoryStream res = new MemoryStream();
                foreach (byte[] r in new byte[][] { Resource(1006, nm.ToArray()), Resource(1045, un.ToArray()), Resource(1077, di.ToArray()), Resource(1007, d7.ToArray()) })
                    res.Write(r, 0, r.Length);
                U32(s, res.Length);
                res.WriteTo(s);

                U32(s, 0);                   // fara straturi
                U16(s, 0);                   // date necomprimate
                byte[] row = new byte[width * 2];
                for (int i = 0; i < n; i++)
                {
                    ushort[] ch = channels[i];
                    for (int y = 0; y < height; y++)
                    {
                        int o = y * width;
                        for (int x = 0; x < width; x++) { row[2 * x] = (byte)(ch[o + x] >> 8); row[2 * x + 1] = (byte)ch[o + x]; }
                        s.Write(row, 0, row.Length);
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------ separarea unei imagini
    public class Result
    {
        public ushort[][] Channels;
        public double OutOfGamut;    // procentul de pixeli pe care pigmentii nu-i pot reda (abatere > 2 %)
        public double MaxError;      // cea mai mare abatere, in procente de luminozitate
        public double[] Coverage;    // cat din imagine acopera fiecare pigment (media proportiilor, %)
    }

    public static class Work
    {
        public static Result Separate(RgbImage img, Settings s, Action<string> status)
        {
            Separator sep = new Separator(s);
            int n = sep.Count;
            if (status != null) status("Computing the color table...");
            sep.BuildLut(delegate(int p) { if (status != null) status("Computing the color table... " + p + "%"); });
            if (status != null) status("Separating the image...");
            long np = (long)img.Width * img.Height;
            Result r = new Result();
            r.Channels = new ushort[n][];
            for (int i = 0; i < n; i++) r.Channels[i] = new ushort[np];
            r.Coverage = new double[n];
            // imaginea se imparte in benzi de randuri, calculate pe toate nucleele procesorului
            long bad = 0;
            double maxErr = 0;
            object sync = new object();
            int bands = Math.Max(1, Math.Min(img.Height, Environment.ProcessorCount * 8));
            ParallelOptions po = new ParallelOptions();
            po.MaxDegreeOfParallelism = Environment.ProcessorCount;
            Parallel.For(0, bands, po, delegate(int band)
            {
                long p0 = (long)img.Height * band / bands * img.Width, p1 = (long)img.Height * (band + 1) / bands * img.Width;
                // pixelii cu aceeasi culoare se repeta des: memoram ultimul
                double[] v = new double[n];
                double[] fw = new double[3], tt = new double[3];
                double[] cov = new double[n];
                long lbad = 0;
                double lmax = 0;
                int lr = -1, lg = -1, lb = -1;
                ushort[] last = new ushort[n];
                double lastErr = 0;
                for (long p = p0; p < p1; p++)
                {
                    int R = img.Px[3 * p], Gc = img.Px[3 * p + 1], B = img.Px[3 * p + 2];
                    if (R != lr || Gc != lg || B != lb)
                    {
                        double tr = R / 65535.0, tg = Gc / 65535.0, tb = B / 65535.0;
                        sep.Lookup(tr, tg, tb, v);
                        sep.Forward(v, fw);
                        sep.Target(tr, tg, tb, tt);
                        lastErr = Math.Max(Math.Abs(fw[0] - tt[0]), Math.Max(Math.Abs(fw[1] - tt[1]), Math.Abs(fw[2] - tt[2])));
                        for (int i = 0; i < n; i++)
                        {
                            double vi = sep.ToChannel(v[i]);
                            last[i] = (ushort)Math.Round((1 - vi) * 65535);
                        }
                        lr = R; lg = Gc; lb = B;
                    }
                    if (lastErr > 0.02) lbad++;
                    if (lastErr > lmax) lmax = lastErr;
                    for (int i = 0; i < n; i++) { r.Channels[i][p] = last[i]; cov[i] += 1 - last[i] / 65535.0; }
                }
                lock (sync)
                {
                    bad += lbad;
                    if (lmax > maxErr) maxErr = lmax;
                    for (int i = 0; i < n; i++) r.Coverage[i] += cov[i];
                }
            });
            for (int i = 0; i < n; i++) r.Coverage[i] = 100 * r.Coverage[i] / Math.Max(1, np);
            r.OutOfGamut = 100.0 * bad / Math.Max(1, np);
            r.MaxError = 100 * maxErr;
            return r;
        }

        public static void WritePsd(string path, RgbImage img, Settings s, Result r)
        {
            // pigmentii, apoi "Paper": culoarea hartiei, plina peste tot (previzualizarea arata tonul hartiei)
            int n = s.Inks.Count;
            string[] names = new string[n + 1];
            double[][] colors = new double[n + 1][];
            ushort[][] ch = new ushort[n + 1][];
            for (int i = 0; i < n; i++) { names[i] = s.Inks[i].Name; colors[i] = Separator.InkColor(s, s.Inks[i]); ch[i] = r.Channels[i]; }
            names[n] = "Paper";
            colors[n] = Separator.PaperColor(s);
            ch[n] = new ushort[(long)img.Width * img.Height];   // 0 = plin
            PsdWriter.Write(path, img.Width, img.Height, names, colors, ch);
        }
    }

    // ------------------------------------------------------------------ legatura cu scriptul
    public static class Exchange
    {
        public static string Dir { get { return Settings.Folder; } }
        public static string Request { get { return Path.Combine(Dir, "request.txt"); } }
        public static string ResultFile { get { return Path.Combine(Dir, "result.txt"); } }
        public static string OutPsd { get { return Path.Combine(Dir, "out.psd"); } }

        public static Dictionary<string, string> ReadRequest()
        {
            Dictionary<string, string> m = new Dictionary<string, string>();
            if (!File.Exists(Request)) return m;
            foreach (string l in File.ReadAllLines(Request, Encoding.UTF8))
            {
                int i = l.IndexOf('=');
                if (i > 0) m[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
            }
            return m;
        }

        public static void Reply(string status, string extra)
        {
            Directory.CreateDirectory(Dir);
            string tmp = ResultFile + ".tmp";
            File.WriteAllText(tmp, "ADDPIGMENTS-RESULT 1\nstatus=" + status + "\n" + (extra ?? "") + "end\n", new UTF8Encoding(false));
            if (File.Exists(ResultFile)) File.Delete(ResultFile);
            File.Move(tmp, ResultFile);
        }
    }

    // ------------------------------------------------------------------ fereastra
    public class MainForm : Form
    {
        static readonly string[] Uses = { "Only where needed", "Balanced", "Preferred" };

        class Row
        {
            public Panel Swatch; public TextBox Name; public NumericUpDown R, G, B; public ComboBox Use; public Button Del, Up, Down;
        }

        // scalarea ecranului (100 % = 96 dpi): pozitiile sunt date pentru 100 % si se inmultesc cu K
        static double k;
        static double K
        {
            get
            {
                if (k == 0) { try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96.0; } catch { k = 1; } }
                return k;
            }
        }
        static int S(int v) { return (int)Math.Round(v * K); }
        static void B(Control c, int x, int y, int w, int h) { c.SetBounds(S(x), S(y), S(w), S(h)); }

        readonly List<Row> rows = new List<Row>();
        readonly Panel list;
        readonly NumericUpDown pr, pg, pb, gAmt, gFrom;
        readonly Row paper;
        readonly Label paperNote;
        readonly ComboBox gcr;
        readonly Label fromL, fromL2;
        readonly Label status;
        readonly Button create, cancel, add, reset;
        readonly string imagePath, docName;
        readonly int spotGain;              // "Spot: Dot Gain N%" citit de script din Color Settings (-1 = necunoscut)
        bool psModel = true;
        int dotGain = 20;
        bool replied;

        public MainForm(string imagePath, string docName) : this(imagePath, docName, -1) { }

        public MainForm(string imagePath, string docName, int spotGain)
        {
            this.spotGain = spotGain;
            this.imagePath = imagePath;
            this.docName = docName;
            Text = "Add Pigments" + (string.IsNullOrEmpty(docName) ? "" : " - " + docName);
            Font = new Font("Segoe UI", 9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(668), S(554));

            Label head = new Label();
            head.Text = "Pigments, in printing order (first layer at the top; move them with \u25B2 \u25BC), then the paper. Colors as RGB values read from one scan of the pigments at full strength and of the bare paper.";
            B(head, 14, 12, 640, 36);
            Controls.Add(head);

            // capetele coloanelor, fiecare centrat deasupra coloanei lui (lista incepe la 14 + chenarul de 1)
            string[] colNames = { "Name", "R", "G", "B", "Use" };
            int[] colX = { 38, 194, 256, 318, 382 }, colW = { 150, 58, 58, 58, 140 };
            for (int i = 0; i < colNames.Length; i++)
            {
                Label c = new Label();
                c.Text = colNames[i];
                c.TextAlign = ContentAlignment.MiddleCenter;
                c.ForeColor = SystemColors.GrayText;
                B(c, 15 + colX[i], 50, colW[i], 18);
                Controls.Add(c);
            }

            list = new Panel();
            B(list, 14, 70, 640, 280);
            list.AutoScroll = true;
            list.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(list);

            add = new Button();
            add.Text = "+ Add pigment";
            B(add, 14, 358, 110, 30);
            OnPress(add, delegate { AddRow(new Ink("New pigment", 220, 40, 40, 0)); Relayout(); });
            Controls.Add(add);

            reset = new Button();
            reset.Text = "Reset to CMYK";
            B(reset, 130, 358, 120, 30);
            OnPress(reset, delegate { if (reset.Enabled) ResetLayers(); });
            Controls.Add(reset);

            // hartia: tot un rand in lista, mereu ultimul, fara sageti si fara stergere
            paper = new Row();
            paper.Swatch = new Panel(); paper.Swatch.BorderStyle = BorderStyle.FixedSingle; paper.Swatch.Cursor = Cursors.Hand;
            paper.Name = new TextBox(); paper.Name.Text = "Paper"; paper.Name.ReadOnly = true; paper.Name.TabStop = false;
            paper.R = Num(0, 0); paper.G = Num(0, 0); paper.B = Num(0, 0);
            paperNote = new Label(); paperNote.Text = "always the last layer"; paperNote.ForeColor = SystemColors.GrayText;
            HookColor(paper);
            list.Controls.AddRange(new Control[] { paper.Swatch, paper.Name, paper.R, paper.G, paper.B, paperNote });
            pr = paper.R; pg = paper.G; pb = paper.B;

            Label gl = new Label();
            gl.Text = "Grays from black only (its tint):";
            B(gl, 14, 402, 230, 22);
            Controls.Add(gl);
            gcr = new ComboBox(); gcr.DropDownStyle = ComboBoxStyle.DropDownList;
            gcr.Items.AddRange(new object[] { "Off", "Light tones only", "Whole image" });
            B(gcr, 248, 399, 140, 24);
            Controls.Add(gcr);
            Label al = new Label();
            al.Text = "Amount %";
            B(al, 402, 402, 70, 22);
            Controls.Add(al);
            gAmt = Num(474, 400); gAmt.Maximum = 100;
            Controls.Add(gAmt);
            fromL = new Label();
            fromL.Text = "Light tones: full effect above";
            B(fromL, 14, 436, 200, 22);
            Controls.Add(fromL);
            gFrom = Num(216, 434); gFrom.Maximum = 100;
            Controls.Add(gFrom);
            fromL2 = new Label();
            fromL2.Text = "% lightness, fading out over the 20 % below.";
            B(fromL2, 284, 436, 370, 22);
            Controls.Add(fromL2);
            gcr.SelectedIndexChanged += delegate
            {
                gAmt.Enabled = gcr.SelectedIndex != 0;
                gFrom.Enabled = fromL.Enabled = fromL2.Enabled = gcr.SelectedIndex == 1;
            };

            status = new Label();
            B(status, 14, 470, 640, 36);
            status.ForeColor = SystemColors.GrayText;
            status.Text = "\"Use\" decides between mixtures that give the same color: \"Only where needed\" keeps a pigment for the colors the others cannot make.";
            Controls.Add(status);

            create = new Button();
            create.Text = "Create";
            B(create, 458, 512, 96, 32);
            OnPress(create, delegate { if (create.Enabled) Run(); });
            Controls.Add(create);
            cancel = new Button();
            cancel.Text = "Cancel";
            B(cancel, 558, 512, 96, 32);
            OnPress(cancel, delegate { Close(); });
            Controls.Add(cancel);
            AcceptButton = create;
            CancelButton = cancel;

            Settings s = Settings.Load();
            pr.Value = s.PaperR; pg.Value = s.PaperG; pb.Value = s.PaperB;
            psModel = s.PsModel;
            dotGain = spotGain >= 0 ? spotGain : s.DotGain;
            gAmt.Value = Math.Max(0, Math.Min(100, s.GcrAmount));
            gFrom.Value = Math.Max(0, Math.Min(100, s.GcrFrom));
            gcr.SelectedIndex = Math.Max(0, Math.Min(2, s.Gcr));
            foreach (Ink k in s.Inks) AddRow(k);
            Relayout();

            if (spotGain >= 0) status.Text += " Photoshop spot dot gain: " + spotGain + " %.";
            if (imagePath == null) { create.Enabled = false; status.Text = "Start it from Photoshop: File > Scripts > Add Pigments."; }

            Shown += delegate { TopMost = true; Activate(); TopMost = false; };
            FormClosed += delegate { if (!replied) { try { Exchange.Reply("cancel", null); } catch { } } };
        }

        static NumericUpDown Num(int x, int y)
        {
            NumericUpDown n = new NumericUpDown();
            n.Minimum = 0; n.Maximum = 255;
            B(n, x, y, 62, 24);
            return n;
        }

        void AddRow(Ink k)
        {
            Row r = new Row();
            r.Swatch = new Panel(); r.Swatch.BorderStyle = BorderStyle.FixedSingle; r.Swatch.Cursor = Cursors.Hand;
            r.Name = new TextBox(); r.Name.Text = k.Name;
            r.R = Num(0, 0); r.G = Num(0, 0); r.B = Num(0, 0);
            r.R.Value = k.R; r.G.Value = k.G; r.B.Value = k.B;
            r.Use = new ComboBox(); r.Use.DropDownStyle = ComboBoxStyle.DropDownList; r.Use.Items.AddRange(Uses);
            r.Use.SelectedIndex = Math.Max(0, Math.Min(2, k.Use));
            r.Del = new Button(); r.Del.Text = "\u00D7";
            r.Up = new Button(); r.Up.Text = "\u25B2";
            r.Down = new Button(); r.Down.Text = "\u25BC";
            OnPress(r.Up, delegate { MoveRow(r, -1); });
            OnPress(r.Down, delegate { MoveRow(r, 1); });
            HookColor(r);
            OnPress(r.Del, delegate
            {
                if (rows.Count <= 1) return;
                rows.Remove(r);
                list.Controls.Remove(r.Swatch); list.Controls.Remove(r.Name); list.Controls.Remove(r.R);
                list.Controls.Remove(r.G); list.Controls.Remove(r.B); list.Controls.Remove(r.Use); list.Controls.Remove(r.Del); list.Controls.Remove(r.Up); list.Controls.Remove(r.Down);
                Relayout();
            });
            list.Controls.AddRange(new Control[] { r.Swatch, r.Name, r.R, r.G, r.B, r.Use, r.Up, r.Down, r.Del });
            rows.Add(r);
        }

        // patratelul de culoare urmeaza valorile R, G, B; clic pe el = alegerea culorii
        void HookColor(Row r)
        {
            EventHandler upd = delegate { r.Swatch.BackColor = Color.FromArgb((int)r.R.Value, (int)r.G.Value, (int)r.B.Value); };
            r.R.ValueChanged += upd; r.G.ValueChanged += upd; r.B.ValueChanged += upd;
            upd(null, null);
            r.Swatch.Click += delegate
            {
                ColorDialog cd = new ColorDialog(); cd.FullOpen = true; cd.Color = r.Swatch.BackColor;
                if (cd.ShowDialog(this) == DialogResult.OK) { r.R.Value = cd.Color.R; r.G.Value = cd.Color.G; r.B.Value = cd.Color.B; }
            };
        }

        // butoanele mici din lista: actioneaza la apasarea mouse-ului (clicul complet nu ajungea mereu la ele);
        // din tastatura (Space/Enter) prin Click, ignorat imediat dupa o apasare de mouse
        static void OnPress(Button b, MethodInvoker act)
        {
            int pressed = 0;
            b.MouseDown += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) { pressed = Environment.TickCount; act(); } };
            b.Click += delegate { if (Environment.TickCount - pressed > 500) act(); };
        }

        // straturile inapoi la CMYK-ul standard din Photoshop, hartia alba; restul setarilor raman
        void ResetLayers()
        {
            foreach (Row r in rows)
            {
                list.Controls.Remove(r.Swatch); list.Controls.Remove(r.Name); list.Controls.Remove(r.R);
                list.Controls.Remove(r.G); list.Controls.Remove(r.B); list.Controls.Remove(r.Use); list.Controls.Remove(r.Del); list.Controls.Remove(r.Up); list.Controls.Remove(r.Down);
            }
            rows.Clear();
            list.AutoScrollPosition = new Point(0, 0);
            foreach (Ink k in Settings.StandardCmyk()) AddRow(k);
            pr.Value = 255; pg.Value = 255; pb.Value = 255;
            Relayout();
        }

        void MoveRow(Row r, int dir)
        {
            int i = rows.IndexOf(r), j = i + dir;
            if (j < 0 || j >= rows.Count) return;
            rows[i] = rows[j]; rows[j] = r;
            Relayout();
        }

        void Relayout()
        {
            int y = 6 - (int)Math.Round(list.VerticalScroll.Value / K);
            foreach (Row r in rows)
            {
                B(r.Swatch, 6, y, 26, 24);
                B(r.Name, 38, y, 150, 24);
                B(r.R, 194, y, 58, 24);
                B(r.G, 256, y, 58, 24);
                B(r.B, 318, y, 58, 24);
                B(r.Use, 382, y, 140, 24);
                B(r.Up, 528, y - 1, 26, 26);
                B(r.Down, 556, y - 1, 26, 26);
                B(r.Del, 590, y - 1, 28, 26);
                y += 32;
            }
            B(paper.Swatch, 6, y, 26, 24);
            B(paper.Name, 38, y, 150, 24);
            B(paper.R, 194, y, 58, 24);
            B(paper.G, 256, y, 58, 24);
            B(paper.B, 318, y, 58, 24);
            B(paperNote, 386, y + 4, 200, 20);
            add.Enabled = rows.Count < 56;
        }

        // pigmentii adaugati peste CMYK (dupa nume), legati cu "+": pentru numele documentului; "0" daca nu e niciunul
        static readonly string[] BaseNames = { "black", "k", "negru", "yellow", "y", "galben", "magenta", "m", "cyan", "c" };
        public static string AddedNames(Settings s)
        {
            List<string> added = new List<string>();
            foreach (Ink k in s.Inks)
                if (Array.IndexOf(BaseNames, k.Name.Trim().ToLowerInvariant()) < 0) added.Add(k.Name.Trim());
            return added.Count == 0 ? "0" : string.Join("+", added.ToArray());
        }

        Settings Current()
        {
            Settings s = new Settings();
            s.PaperR = (int)pr.Value; s.PaperG = (int)pg.Value; s.PaperB = (int)pb.Value;
            s.Gcr = gcr.SelectedIndex; s.GcrAmount = (int)gAmt.Value; s.GcrFrom = (int)gFrom.Value;
            s.PsModel = psModel; s.DotGain = dotGain;
            foreach (Row r in rows)
                s.Inks.Add(new Ink(r.Name.Text.Trim().Length > 0 ? r.Name.Text.Trim() : "Pigment", (int)r.R.Value, (int)r.G.Value, (int)r.B.Value, r.Use.SelectedIndex));
            return s;
        }

        void Run()
        {
            Settings s = Current();
            s.Save();
            create.Enabled = false; add.Enabled = false; reset.Enabled = false; list.Enabled = false; gcr.Enabled = false;
            Thread t = new Thread(delegate()
            {
                try
                {
                    Action<string> st = delegate(string m) { BeginInvoke((MethodInvoker)delegate { status.Text = m; }); };
                    RgbImage img = RgbImage.ReadTiff(imagePath);
                    Result r = Work.Separate(img, s, st);
                    st("Writing the Photoshop document...");
                    Work.WritePsd(Exchange.OutPsd, img, s, r);
                    StringBuilder ex = new StringBuilder();
                    ex.Append("psd=").Append(Exchange.OutPsd).Append('\n');
                    ex.Append("outofgamut=").Append(r.OutOfGamut.ToString("0.0", CultureInfo.InvariantCulture)).Append('\n');
                    ex.Append("maxerror=").Append(r.MaxError.ToString("0.0", CultureInfo.InvariantCulture)).Append('\n');
                    ex.Append("added=").Append(AddedNames(s)).Append('\n');
                    Exchange.Reply("ok", ex.ToString());
                    replied = true;
                    BeginInvoke((MethodInvoker)delegate { Close(); });
                }
                catch (Exception e)
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        status.Text = "Error: " + e.Message;
                        create.Enabled = true; add.Enabled = true; reset.Enabled = true; list.Enabled = true; gcr.Enabled = true;
                    });
                }
            });
            t.IsBackground = true;
            t.Start();
        }
    }

    public static class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        public static int Main(string[] args)
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            // test fara fereastra: AddPigments.exe /test in.tif out.psd  (foloseste culorile salvate)
            if (args.Length >= 3 && args[0] == "/test")
            {
                Settings s = Settings.Load();
                DateTime t0 = DateTime.Now;
                RgbImage img = RgbImage.ReadTiff(args[1]);
                Console.WriteLine("read " + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " s");
                DateTime last = DateTime.Now;
                Result r = Work.Separate(img, s, delegate(string m) { if (m.EndsWith("...")) { Console.WriteLine(m + " at " + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " s"); } });
                Console.WriteLine("separated " + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " s");
                Work.WritePsd(args[2], img, s, r);
                Console.WriteLine("size " + img.Width + "x" + img.Height + ", " + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " s");
                Console.WriteLine("out of gamut " + r.OutOfGamut.ToString("0.00") + " %, max error " + r.MaxError.ToString("0.0") + " %");
                for (int i = 0; i < s.Inks.Count; i++) Console.WriteLine(s.Inks[i].Name + " coverage " + r.Coverage[i].ToString("0.0") + " %");
                return 0;
            }
            // modelul: AddPigments.exe /model in.tif model.tif - culoarea pe care o dau pigmentii, dupa separare
            if (args.Length >= 3 && args[0] == "/model")
            {
                Settings s = Settings.Load();
                Separator sp = new Separator(s);
                sp.BuildLut(null);
                RgbImage img = RgbImage.ReadTiff(args[1]);
                double[] v = new double[sp.Count], f = new double[3];
                for (long p = 0; p < (long)img.Width * img.Height; p++)
                {
                    sp.Lookup(img.Px[3 * p] / 65535.0, img.Px[3 * p + 1] / 65535.0, img.Px[3 * p + 2] / 65535.0, v);
                    for (int i = 0; i < v.Length; i++) v[i] = Math.Round(Math.Max(0, Math.Min(1, v[i])) * 65535) / 65535;
                    sp.Forward(v, f);
                    for (int c = 0; c < 3; c++) img.Px[3 * p + c] = (ushort)Math.Round(f[c] * 65535);
                }
                img.WriteTiff(args[2]);
                return 0;
            }
            // diferenta dintre doua TIFF-uri RGB: AddPigments.exe /diff a.tif b.tif
            if (args.Length >= 3 && args[0] == "/diff")
            {
                RgbImage a = RgbImage.ReadTiff(args[1]), b = RgbImage.ReadTiff(args[2]);
                double max = 0, sum = 0; long cnt = 0, maxAt = 0;
                for (long p = 0; p < a.Px.Length; p++)
                {
                    double d = Math.Abs(a.Px[p] - b.Px[p]) / 257.0;
                    sum += d; cnt++;
                    if (d > max) { max = d; maxAt = p; }
                }
                long px = maxAt / 3;
                Console.WriteLine("mean " + (sum / cnt).ToString("0.00") + " levels, max " + max.ToString("0.0") + " at x=" + (px % a.Width) + " y=" + (px / a.Width)
                    + " a=" + (a.Px[3 * px] / 257) + "," + (a.Px[3 * px + 1] / 257) + "," + (a.Px[3 * px + 2] / 257)
                    + " b=" + (b.Px[3 * px] / 257) + "," + (b.Px[3 * px + 1] / 257) + "," + (b.Px[3 * px + 2] / 257));
                return 0;
            }
            // saturatia a doua TIFF-uri: AddPigments.exe /sat orig.tif alt.tif
            if (args.Length >= 3 && args[0] == "/sat")
            {
                RgbImage a = RgbImage.ReadTiff(args[1]), b = RgbImage.ReadTiff(args[2]);
                double ca = 0, cb = 0, la = 0, lb = 0; long cnt = 0, np = (long)a.Width * a.Height;
                double[] ka = new double[5], kb = new double[5]; long[] kc = new long[5];
                for (long p = 0; p < np; p++)
                {
                    double ar = a.Px[3 * p] / 65535.0, ag = a.Px[3 * p + 1] / 65535.0, ab = a.Px[3 * p + 2] / 65535.0;
                    double br = b.Px[3 * p] / 65535.0, bg = b.Px[3 * p + 1] / 65535.0, bb = b.Px[3 * p + 2] / 65535.0;
                    double c1 = Math.Max(ar, Math.Max(ag, ab)) - Math.Min(ar, Math.Min(ag, ab));
                    double c2 = Math.Max(br, Math.Max(bg, bb)) - Math.Min(br, Math.Min(bg, bb));
                    double l1 = 0.2126 * ar + 0.7152 * ag + 0.0722 * ab;
                    la += l1; lb += 0.2126 * br + 0.7152 * bg + 0.0722 * bb;
                    ca += c1; cb += c2; cnt++;
                    int k = Math.Min(4, (int)(l1 * 5));
                    ka[k] += c1; kb[k] += c2; kc[k]++;
                }
                Console.WriteLine("chroma " + (100 * ca / cnt).ToString("0.0") + " -> " + (100 * cb / cnt).ToString("0.0") + " (" + (100 * cb / ca).ToString("0") + " %), lightness " + (100 * la / cnt).ToString("0.0") + " -> " + (100 * lb / cnt).ToString("0.0"));
                for (int k = 0; k < 5; k++) if (kc[k] > 0)
                    Console.WriteLine("  L " + (k * 20) + "-" + (k * 20 + 20) + "%: " + (100.0 * kc[k] / cnt).ToString("0") + " % of px, chroma " + (100 * ka[k] / kc[k]).ToString("0.0") + " -> " + (100 * kb[k] / kc[k]).ToString("0.0"));
                return 0;
            }
            // imaginea ferestrei, fara s-o arate pe ecran: /shot out.png
            if (args.Length >= 2 && args[0] == "/shot")
            {
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                MainForm f = new MainForm(null, null);
                f.StartPosition = FormStartPosition.Manual;
                f.Location = new Point(-5000, -5000);
                f.ShowInTaskbar = false;
                f.Show();
                Application.DoEvents();
                using (Bitmap bmp = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height)); bmp.Save(args[1], System.Drawing.Imaging.ImageFormat.Png); }
                f.Close();
                try { File.Delete(Exchange.ResultFile); } catch { }
                return 0;
            }
            // verificarea canalului Paper: /paperdiff model.tif ps.tif r g b  (model * hartie, in lumina liniara, fata de Photoshop)
            if (args.Length >= 6 && args[0] == "/paperdiff")
            {
                RgbImage a = RgbImage.ReadTiff(args[1]), b = RgbImage.ReadTiff(args[2]);
                double[] pl = { Separator.Lin(int.Parse(args[3]) / 255.0), Separator.Lin(int.Parse(args[4]) / 255.0), Separator.Lin(int.Parse(args[5]) / 255.0) };
                double sum = 0, max = 0; long cnt = 0;
                for (long p = 0; p < a.Px.Length; p++)
                {
                    double e = Separator.Enc(Separator.Lin(a.Px[p] / 65535.0) * pl[p % 3]) * 255, d = Math.Abs(e - b.Px[p] / 257.0);
                    sum += d; cnt++; max = Math.Max(max, d);
                }
                Console.WriteLine("mean " + (sum / cnt).ToString("0.00") + " levels, max " + max.ToString("0.0") + "; white in Photoshop: " + (b.Px[0] / 257) + "," + (b.Px[1] / 257) + "," + (b.Px[2] / 257));
                return 0;
            }
            // profilul de luminozitate pe coloane si randuri (pentru gasirea marginilor imaginii): /profile x.tif
            if (args.Length >= 2 && args[0] == "/profile")
            {
                RgbImage a = RgbImage.ReadTiff(args[1]);
                Func<long, double> L = delegate(long p) { return (0.2126 * a.Px[3 * p] + 0.7152 * a.Px[3 * p + 1] + 0.0722 * a.Px[3 * p + 2]) / 65535.0 * 255; };
                StringBuilder sb = new StringBuilder("cols (rows " + a.Height / 3 + ".." + 2 * a.Height / 3 + "):\n");
                for (int x = 0; x < a.Width; x++)
                {
                    double s = 0; int c = 0;
                    for (int y = a.Height / 3; y < 2 * a.Height / 3; y++) { s += L((long)y * a.Width + x); c++; }
                    sb.Append(x).Append(':').Append((s / c).ToString("0")).Append(' ');
                }
                sb.Append("\nrows (cols " + a.Width / 3 + ".." + 2 * a.Width / 3 + "):\n");
                for (int y = 0; y < a.Height; y++)
                {
                    double s = 0; int c = 0;
                    for (int x = a.Width / 3; x < 2 * a.Width / 3; x++) { s += L((long)y * a.Width + x); c++; }
                    sb.Append(y).Append(':').Append((s / c).ToString("0")).Append(' ');
                }
                Console.WriteLine(sb.ToString());
                return 0;
            }
            // compara doua imagini pe zonele date (x0 y0 x1 y1 in fiecare): /compare a.tif ax0 ay0 ax1 ay1 b.tif bx0 by0 bx1 by1
            if (args.Length >= 11 && args[0] == "/compare")
            {
                RgbImage a = RgbImage.ReadTiff(args[1]), b = RgbImage.ReadTiff(args[6]);
                double[] ra = new double[4], rb = new double[4];
                for (int k = 0; k < 4; k++) { ra[k] = double.Parse(args[2 + k]); rb[k] = double.Parse(args[7 + k]); }
                int W = 300, H = (int)Math.Round(W * (ra[3] - ra[1]) / (ra[2] - ra[0]));
                // media pe celule (fiecare celula acopera cateva pixeli; tolereaza o aliniere imperfecta)
                Func<RgbImage, double[], int, int, double[]> cell = delegate(RgbImage im, double[] r, int cx, int cy)
                {
                    double x0 = r[0] + (r[2] - r[0]) * cx / W, x1 = r[0] + (r[2] - r[0]) * (cx + 1) / W;
                    double y0 = r[1] + (r[3] - r[1]) * cy / H, y1 = r[1] + (r[3] - r[1]) * (cy + 1) / H;
                    double[] s = new double[3]; int n = 0;
                    for (int y = (int)y0; y < Math.Max((int)y0 + 1, (int)y1); y++)
                        for (int x = (int)x0; x < Math.Max((int)x0 + 1, (int)x1); x++)
                        { long p = (long)y * im.Width + x; for (int c = 0; c < 3; c++) s[c] += im.Px[3 * p + c] / 65535.0; n++; }
                    for (int c = 0; c < 3; c++) s[c] /= n;
                    return s;
                };
                int bins = 10;
                double[] cA = new double[bins], cB = new double[bins], lB = new double[bins]; long[] cnt = new long[bins];
                double[,] mA = new double[bins, 3], mB = new double[bins, 3];
                double tA = 0, tB = 0, dL = 0; long tot = 0;
                RgbImage outA = new RgbImage(), outB = new RgbImage();
                outA.Width = outB.Width = W; outA.Height = outB.Height = H;
                outA.Px = new ushort[W * H * 3]; outB.Px = new ushort[W * H * 3];
                for (int cy = 0; cy < H; cy++)
                    for (int cx = 0; cx < W; cx++)
                    {
                        double[] pa = cell(a, ra, cx, cy), pb = cell(b, rb, cx, cy);
                        for (int c = 0; c < 3; c++) { outA.Px[(cy * W + cx) * 3 + c] = (ushort)(pa[c] * 65535); outB.Px[(cy * W + cx) * 3 + c] = (ushort)(pb[c] * 65535); }
                        double la = 0.2126 * pa[0] + 0.7152 * pa[1] + 0.0722 * pa[2], lb = 0.2126 * pb[0] + 0.7152 * pb[1] + 0.0722 * pb[2];
                        double ca = Math.Max(pa[0], Math.Max(pa[1], pa[2])) - Math.Min(pa[0], Math.Min(pa[1], pa[2]));
                        double cb = Math.Max(pb[0], Math.Max(pb[1], pb[2])) - Math.Min(pb[0], Math.Min(pb[1], pb[2]));
                        int k = Math.Min(bins - 1, (int)(la * bins));
                        cA[k] += ca; cB[k] += cb; lB[k] += lb; cnt[k]++;
                        for (int c = 0; c < 3; c++) { mA[k, c] += pa[c]; mB[k, c] += pb[c]; }
                        tA += ca; tB += cb; dL += lb - la; tot++;
                    }
                outA.WriteTiff("cmpA.tif"); outB.WriteTiff("cmpB.tif");
                Console.WriteLine("cells " + W + "x" + H + "; chroma A " + (100 * tA / tot).ToString("0.0") + " B " + (100 * tB / tot).ToString("0.0") + " (B/A " + (100 * tB / tA).ToString("0") + " %); lightness B-A " + (100 * dL / tot).ToString("0.0"));
                for (int k = 0; k < bins; k++) if (cnt[k] > 0)
                    Console.WriteLine("A lightness " + (k * 10) + "-" + (k * 10 + 10) + "%: " + (100.0 * cnt[k] / tot).ToString("0") + " % cells | chroma A " + (100 * cA[k] / cnt[k]).ToString("0.0") + " B " + (100 * cB[k] / cnt[k]).ToString("0.0")
                        + " | B lightness " + (100 * lB[k] / cnt[k]).ToString("0")
                        + " | mean A " + (255 * mA[k, 0] / cnt[k]).ToString("0") + "," + (255 * mA[k, 1] / cnt[k]).ToString("0") + "," + (255 * mA[k, 2] / cnt[k]).ToString("0")
                        + " B " + (255 * mB[k, 0] / cnt[k]).ToString("0") + "," + (255 * mB[k, 1] / cnt[k]).ToString("0") + "," + (255 * mB[k, 2] / cnt[k]).ToString("0"));
                return 0;
            }
            // test controlat: AddPigments.exe /synth out.psd i j  - pigmentii i si j in 11x11 trepte (petice de 20 px)
            if (args.Length >= 4 && args[0] == "/synth")
            {
                Settings s = Settings.Load();
                int i1 = int.Parse(args[2]), i2 = int.Parse(args[3]);
                int W = 220, H = 220;
                ushort[][] ch = { new ushort[W * H], new ushort[W * H] };
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                    {
                        ch[0][y * W + x] = (ushort)Math.Round((1 - (x / 20) / 10.0) * 65535);
                        ch[1][y * W + x] = (ushort)Math.Round((1 - (y / 20) / 10.0) * 65535);
                    }
                PsdWriter.Write(args[1], W, H, new[] { s.Inks[i1].Name, s.Inks[i2].Name },
                    new[] { Separator.InkColor(s, s.Inks[i1]), Separator.InkColor(s, s.Inks[i2]) }, ch);
                return 0;
            }
            // grila fina: AddPigments.exe /synth21 out.psd i j  - 21x21 trepte de 5 % (petice de 12 px)
            if (args.Length >= 4 && args[0] == "/synth21")
            {
                Settings s = Settings.Load();
                int i1 = int.Parse(args[2]), i2 = int.Parse(args[3]);
                int W = 252, H = 252;
                ushort[][] ch = { new ushort[W * H], new ushort[W * H] };
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                    {
                        ch[0][y * W + x] = (ushort)Math.Round((1 - (x / 12) / 20.0) * 65535);
                        ch[1][y * W + x] = (ushort)Math.Round((1 - (y / 12) / 20.0) * 65535);
                    }
                PsdWriter.Write(args[1], W, H, new[] { s.Inks[i1].Name, s.Inks[i2].Name },
                    new[] { Separator.InkColor(s, s.Inks[i1]), Separator.InkColor(s, s.Inks[i2]) }, ch);
                return 0;
            }
            // analiza grilei fine: AddPigments.exe /fit ps.tif i j  - curbele pigmentilor singuri si ipotezele de suprapunere
            if (args.Length >= 4 && args[0] == "/fit")
            {
                Settings s = Settings.Load();
                RgbImage a = RgbImage.ReadTiff(args[1]);
                int i1 = int.Parse(args[2]), i2 = int.Parse(args[3]);
                Func<int, int, int, double> at = delegate(int x, int y, int c) { long p = (long)(y * 12 + 6) * a.Width + x * 12 + 6; return a.Px[3 * p + c] / 65535.0; };
                Func<double, double> lin = delegate(double e) { return e <= 0.04045 ? e / 12.92 : Math.Pow((e + 0.055) / 1.055, 2.4); };
                Func<double, double> enc = delegate(double l) { return l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055; };
                double[] c1 = Separator.InkColor(s, s.Inks[i1]), c2 = Separator.InkColor(s, s.Inks[i2]);
                Console.WriteLine("paper " + (at(0, 0, 0) * 255).ToString("0.0") + "," + (at(0, 0, 1) * 255).ToString("0.0") + "," + (at(0, 0, 2) * 255).ToString("0.0"));
                Console.WriteLine("full " + s.Inks[i1].Name + " " + (at(20, 0, 0) * 255).ToString("0.0") + "," + (at(20, 0, 1) * 255).ToString("0.0") + "," + (at(20, 0, 2) * 255).ToString("0.0") + "  set " + (c1[0] * 255).ToString("0") + "," + (c1[1] * 255).ToString("0") + "," + (c1[2] * 255).ToString("0"));
                Console.WriteLine("full " + s.Inks[i2].Name + " " + (at(0, 20, 0) * 255).ToString("0.0") + "," + (at(0, 20, 1) * 255).ToString("0.0") + "," + (at(0, 20, 2) * 255).ToString("0.0") + "  set " + (c2[0] * 255).ToString("0") + "," + (c2[1] * 255).ToString("0") + "," + (c2[2] * 255).ToString("0"));
                // curba D(v) = (1 - lin S(v)) / (1 - lin S(1)), pe canalele care absorb mult
                for (int k = 0; k < 2; k++)
                {
                    StringBuilder sb = new StringBuilder("D " + (k == 0 ? s.Inks[i1].Name : s.Inks[i2].Name) + ":");
                    for (int st = 0; st <= 20; st++)
                    {
                        sb.Append(' ');
                        for (int c = 0; c < 3; c++)
                        {
                            double full = k == 0 ? at(20, 0, c) : at(0, 20, c), cur = k == 0 ? at(st, 0, c) : at(0, st, c);
                            double den = 1 - lin(full);
                            sb.Append(den > 0.3 ? ((1 - lin(cur)) / den).ToString("0.000") : "-").Append(c < 2 ? "/" : "");
                        }
                    }
                    Console.WriteLine(sb.ToString());
                }
                // ipoteze pentru suprapunere: inmultire in lumina liniara / in valori codate
                double eL = 0, eE = 0, mL = 0, mE = 0; int cnt = 0;
                for (int y = 1; y <= 20; y++)
                    for (int x = 1; x <= 20; x++)
                        for (int c = 0; c < 3; c++)
                        {
                            double m = at(x, y, c), s1 = at(x, 0, c), s2 = at(0, y, c);
                            double pl = enc(lin(s1) * lin(s2)), pe = s1 * s2;
                            double dl = Math.Abs(pl - m) * 255, de = Math.Abs(pe - m) * 255;
                            eL += dl; eE += de; mL = Math.Max(mL, dl); mE = Math.Max(mE, de); cnt++;
                        }
                Console.WriteLine("overlap linear-multiply: mean " + (eL / cnt).ToString("0.00") + " max " + mL.ToString("0.0") + " levels;  encoded-multiply: mean " + (eE / cnt).ToString("0.00") + " max " + mE.ToString("0.0"));
                return 0;
            }
            // valorile din centrul peticelor: AddPigments.exe /dump x.tif
            if (args.Length >= 2 && args[0] == "/dump")
            {
                RgbImage a = RgbImage.ReadTiff(args[1]);
                for (int j = 0; j < 11; j++)
                {
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < 11; i++)
                    {
                        long p = (long)(j * 20 + 10) * a.Width + i * 20 + 10;
                        sb.Append((a.Px[3 * p] / 257.0).ToString("0.0")).Append(',').Append((a.Px[3 * p + 1] / 257.0).ToString("0.0")).Append(',').Append((a.Px[3 * p + 2] / 257.0).ToString("0.0")).Append("  ");
                    }
                    Console.WriteLine(sb.ToString());
                }
                return 0;
            }
            // un singur punct: AddPigments.exe /node r g b (0..255)
            if (args.Length >= 4 && args[0] == "/node")
            {
                Settings s = Settings.Load();
                Separator sp = new Separator(s);
                double[] t = { double.Parse(args[1]) / 255, double.Parse(args[2]) / 255, double.Parse(args[3]) / 255 };
                double[] v = new double[sp.Count], f = new double[3];
                sp.Trace = true;
                double gw = sp.GcrWeight(t[0], t[1], t[2]);
                sp.Target(t[0], t[1], t[2], t);
                sp.SolveNode(t, v);
                Console.WriteLine("target " + (t[0] * 255).ToString("0.0") + " " + (t[1] * 255).ToString("0.0") + " " + (t[2] * 255).ToString("0.0"));
                Console.WriteLine("gcr weight " + gw.ToString("0.00") + (sp.BlackName != null ? " (" + sp.BlackName + ")" : ""));
                sp.Forward(v, f);
                for (int i = 0; i < sp.Count; i++) Console.WriteLine(s.Inks[i].Name + " " + v[i].ToString("0.0000"));
                Console.WriteLine("result " + (f[0] * 255).ToString("0.0") + " " + (f[1] * 255).ToString("0.0") + " " + (f[2] * 255).ToString("0.0"));
                return 0;
            }
            // imagine de test: sus nuante saturate (de la plin la alb), jos o pana de griuri
            if (args.Length >= 2 && args[0] == "/gen")
            {
                RgbImage g = new RgbImage();
                g.Width = 720; g.Height = 400;
                g.Px = new ushort[g.Width * g.Height * 3];
                for (int y = 0; y < g.Height; y++)
                    for (int x = 0; x < g.Width; x++)
                    {
                        double r, gg, b;
                        if (y < 300)
                        {
                            double h = x / (double)g.Width * 6, f = h - Math.Floor(h);
                            int sct = (int)Math.Floor(h) % 6;
                            double[] c = sct == 0 ? new[] { 1, f, 0 } : sct == 1 ? new[] { 1 - f, 1, 0 } : sct == 2 ? new[] { 0, 1, f }
                                       : sct == 3 ? new[] { 0, 1 - f, 1 } : sct == 4 ? new[] { f, 0, 1 } : new[] { 1, 0, 1 - f };
                            double sat = 1 - y / 300.0;
                            r = 1 - sat * (1 - c[0]); gg = 1 - sat * (1 - c[1]); b = 1 - sat * (1 - c[2]);
                            if (y > 150) { double dk = (y - 150) / 150.0 * 0; r *= 1 - dk; }
                        }
                        else { r = gg = b = x / (double)(g.Width - 1); }
                        int o = (y * g.Width + x) * 3;
                        g.Px[o] = (ushort)(r * 65535); g.Px[o + 1] = (ushort)(gg * 65535); g.Px[o + 2] = (ushort)(b * 65535);
                    }
                g.WriteTiff(args[1]);
                return 0;
            }
            // fereastra la marimea reala a ecranului (fara marirea ca imagine a Windows, care strica clicurile pe butoanele mici)
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Dictionary<string, string> req = Exchange.ReadRequest();
            string image = null, doc = null;
            if (req.ContainsKey("image") && File.Exists(req["image"])) image = req["image"];
            if (req.ContainsKey("doc")) doc = req["doc"];
            int spotGain = -1;
            if (req.ContainsKey("dotgain")) int.TryParse(req["dotgain"], out spotGain);
            try { if (File.Exists(Exchange.Request)) File.Delete(Exchange.Request); } catch { }
            Application.Run(new MainForm(image, doc, spotGain));
            return 0;
        }
    }
}
