using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

// Avoid CS0104 (Image) ambiguity
using Img = SixLabors.ImageSharp.Image;

class Program
{
    // ========= CONFIGURATION =========
    static string[] INPUT_IMAGES = {
        @"E:\University File\New folder\Video\Lenna.png",
        @"E:\University File\New folder\Video\lenna1.png",
        @"E:\University File\New folder\Video\lenna2.png"
    };

    static string SECRET = @"E:\University File\New folder\Video\secret.bin";
    static string STEGO_PREFIX = @"E:\University File\New folder\Video\stego_";
    static string OUT_BIN_PREFIX = @"E:\University File\New folder\Video\recovered_";
    static string BINARY_VISUAL_PREF = @"E:\University File\New folder\Video\binary_";
    static string POSITIONS_PREFIX = @"E:\University File\New folder\Video\positions_";

    // Payload (fixed 2048 bytes)
    static int TARGET_BYTES = 2048;
    static string SECRET_TEXT =
        "Md farhadul Islam. Now-a-days a book fair is very popular in big cities and towns. " +
        "It creates a sense of interest for books among the books lovers. In a book fair many " +
        "book stalls are set up with colourful things. Many kinds of books such as fictions, dramas, " +
        "novels, story books, children books, text books reference books are displayed for sale. " +
        "Food and drink stalls are also set up. Seminars and cultural programmes are sometimes held. " +
        "A book fair becomes a gathering place for both writers and readers. It is an opportunity for " +
        "the readers to meet the writers physically. The biggest book fair in our country is Ekushey " +
        "Boi Mela which is a month long book fair. It is books which help us to widen our outlook and " +
        "knowledge. From these sense a book fair plays an important role in our life.";

    // Selection / Mask
    static int INITIAL_K = 5500; // starting guess: base pixels (auto-adjusts per image)
    static int DOT_SIZE = 1;    // 1 = 1x1, 3 = 3x3 black squares in mask
    static int BLOCK_SIZE = 8;    // 8x8 block DCT

    // Palindrome channel patterns (avg ~2 channels per pixel)
    static readonly string[] PALINDROME_PATTERNS = {
        "RG","GB","BR","RG","GB","BR",
        "RG","GB","BR","RG","GB","BR"
    };

    static void Main()
    {
        try
        {
            // Prepare payload
            var payload = PrepareFixedPayload(SECRET_TEXT, TARGET_BYTES);
            Directory.CreateDirectory(Path.GetDirectoryName(SECRET)!);
            File.WriteAllBytes(SECRET, payload);

            Console.WriteLine("=== MULTI-IMAGE STEGO with Block-DCT Selection & Binary Masks ===");
            Console.WriteLine($"Target bytes: {TARGET_BYTES} (bits={TARGET_BYTES * 8})");
            Console.WriteLine($"Patterns    : {string.Join(",", PALINDROME_PATTERNS)}  (avg ch/pixel={GetAverageChannels(PALINDROME_PATTERNS):F2})");
            Console.WriteLine($"Block size  : {BLOCK_SIZE}x{BLOCK_SIZE}");
            Console.WriteLine($"Mask dots   : {DOT_SIZE} (black=selected, white=unselected)");
            Console.WriteLine();

            for (int i = 0; i < INPUT_IMAGES.Length; i++)
            {
                string inputImage = INPUT_IMAGES[i];
                string stegoImage = $"{STEGO_PREFIX}{i + 1}.png";
                string outBin = $"{OUT_BIN_PREFIX}{i + 1}.bin";
                string binaryVisual = $"{BINARY_VISUAL_PREF}{i + 1}.png";
                string posTxt = $"{POSITIONS_PREFIX}{i + 1}.txt";

                Console.WriteLine($"\n=== PROCESSING {Path.GetFileName(inputImage)} ===");
                if (!File.Exists(inputImage))
                {
                    Console.WriteLine($"❌ Not found: {inputImage}");
                    continue;
                }

                // Ensure capacity and write positions (content-aware)
                int bitsNeeded = payload.Length * 8; // includes 4-byte length header
                int kUsed = EnsurePositionsCapacity_BlockDct(inputImage, bitsNeeded, posTxt, INITIAL_K);

                // Create binary mask (black=selected, white=unselected)
                CreateBinaryMaskFromPositions(inputImage, posTxt, binaryVisual, DOT_SIZE);

                // Embed → Stego
                var positions = ReadPositions(posTxt);
                EmbedBitsIntoImage(inputImage, BytesToBits(payload), positions, stegoImage);

                // Extract → recovered
                var recoveredBits = ExtractBitsFromImage(stegoImage, bitsNeeded, positions);
                var recovered = BitsToBytes(recoveredBits);
                File.WriteAllBytes(outBin, recovered);

                // Verify
                string extractedText = ExtractTextFromPaddedPayload(recovered);
                bool success = extractedText == SECRET_TEXT;

                // Quality
                RunQualityMetrics(inputImage, stegoImage);

                // Stats
                using var img = Img.Load<Rgba32>(inputImage);
                int totalPix = img.Width * img.Height;
                int capBits = positions.Count; // bits capacity
                int uniqPix = UniquePixelCount(positions);
                double util = 100.0 * bitsNeeded / Math.Max(1, capBits);

                Console.WriteLine("=== RESULTS ===");
                Console.WriteLine($"Image size              : {img.Width}x{img.Height}");
                Console.WriteLine($"Base pixels used (K)    : {kUsed} (unique coords: {uniqPix})");
                Console.WriteLine($"Positions (bits)        : {capBits} (~{capBits / 8} bytes)");
                Console.WriteLine($"Payload bits            : {bitsNeeded}");
                Console.WriteLine($"Utilization             : {util:F1}%");
                Console.WriteLine($"Pixel usage ratio       : {uniqPix}/{totalPix} = {(100.0 * uniqPix / totalPix):F2}%");
                Console.WriteLine($"Extract OK              : {success}");
                Console.WriteLine($"Positions file          : {posTxt}");
                Console.WriteLine($"Binary mask             : {binaryVisual}");
                Console.WriteLine($"Stego image             : {stegoImage}");
                Console.WriteLine($"Recovered payload       : {outBin}");
            }

            Console.WriteLine("\n🎉 ALL IMAGES PROCESSED.");
        }
        catch (Exception ex)
        {
            Console.WriteLine("ERROR: " + ex.Message);
            Console.WriteLine("Stack Trace: " + ex.StackTrace);
        }
    }

    // ========= CONTENT-AWARE SELECTION (8×8 Block DCT) =========

    static int EnsurePositionsCapacity_BlockDct(string inPath, int bitsNeeded, string outPos, int initialK)
    {
        double avgCh = GetAverageChannels(PALINDROME_PATTERNS); // ≈2
        int kEst = Math.Max(initialK, (int)Math.Ceiling(bitsNeeded / avgCh));
        int maxK = ImagePixelCount(inPath); // cannot use more base pixels than pixels

        kEst = Math.Min(kEst, maxK);

        for (; ; )
        {
            RunPositions_BlockDct(inPath, kEst, outPos, BLOCK_SIZE);
            int cap = ReadPositions(outPos).Count; // bits
            if (cap >= bitsNeeded) return kEst;

            int more = (int)Math.Ceiling((bitsNeeded - cap) / avgCh);
            int next = Math.Min(maxK, kEst + Math.Max(1, more));
            if (next == kEst)
                throw new Exception($"Not enough capacity even at K={kEst} (cap {cap} < {bitsNeeded}).");
            kEst = next;
        }
    }

    static void RunPositions_BlockDct(string inPng, int K_basePixels, string outPos, int block)
    {
        var score = BuildBlockDctScoreMap(inPng, block);
        int H = score.GetLength(0), W = score.GetLength(1);

        // Flatten and sort by descending score
        var all = new List<(int y, int x, double s)>(H * W);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                all.Add((y, x, score[y, x]));
        all.Sort((a, b) => b.s.CompareTo(a.s));

        if (K_basePixels > all.Count) K_basePixels = all.Count;

        var positions = new List<(int y, int x, int channel)>(K_basePixels * 2);
        int pattIdx = 0;
        for (int i = 0; i < K_basePixels; i++)
        {
            var (y, x, _) = all[i];
            foreach (int ch in GetChannelsFromPattern(PALINDROME_PATTERNS[pattIdx]))
                positions.Add((y, x, ch));
            pattIdx = (pattIdx + 1) % PALINDROME_PATTERNS.Length;
        }

        WritePositions(outPos, positions);
        Console.WriteLine($"   [K={K_basePixels}] positions written: {positions.Count} bits");
    }

    // Build spatial score: per 8x8 block, sum |AC| (exclude DC) and assign to all pixels in that block
    static double[,] BuildBlockDctScoreMap(string path, int block)
    {
        var gray = LoadGrayscale(path);
        int H = gray.GetLength(0), W = gray.GetLength(1);
        var score = new double[H, W];

        for (int y0 = 0; y0 < H; y0 += block)
        {
            int bh = Math.Min(block, H - y0);
            for (int x0 = 0; x0 < W; x0 += block)
            {
                int bw = Math.Min(block, W - x0);

                var blk = new double[bh, bw];
                for (int yy = 0; yy < bh; yy++)
                    for (int xx = 0; xx < bw; xx++)
                        blk[yy, xx] = gray[y0 + yy, x0 + xx];

                var dct = Dct2D(blk);

                double energy = 0.0;
                for (int u = 0; u < bh; u++)
                    for (int v = 0; v < bw; v++)
                        if (!(u == 0 && v == 0)) // exclude DC
                            energy += Math.Abs(dct[u, v]);

                for (int yy = 0; yy < bh; yy++)
                    for (int xx = 0; xx < bw; xx++)
                        score[y0 + yy, x0 + xx] = energy;
            }
        }
        return score;
    }

    // ========= Payload helpers =========
    static byte[] PrepareFixedPayload(string text, int targetBytes)
    {
        byte[] txt = Encoding.UTF8.GetBytes(text);
        var payload = new byte[targetBytes];

        // 4-byte length header (little endian)
        var len = BitConverter.GetBytes(txt.Length);
        Array.Copy(len, 0, payload, 0, 4);

        int copy = Math.Min(txt.Length, targetBytes - 4);
        Array.Copy(txt, 0, payload, 4, copy);

        // remaining bytes stay zero
        return payload;
    }

    static string ExtractTextFromPaddedPayload(byte[] payload)
    {
        if (payload.Length < 4) return string.Empty;
        int textLength = BitConverter.ToInt32(payload, 0);
        if (textLength <= 0 || textLength > payload.Length - 4) return "Invalid payload";
        return Encoding.UTF8.GetString(payload, 4, textLength);
    }

    // ========= Image utilities =========
    static int ImagePixelCount(string path)
    {
        using var img = Img.Load<Rgba32>(path);
        return img.Width * img.Height;
    }

    static double[,] LoadGrayscale(string path)
    {
        using var img = Img.Load<Rgba32>(path);
        int h = img.Height, w = img.Width;
        var g = new double[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var p = img[x, y];
                g[y, x] = 0.299 * p.R + 0.587 * p.G + 0.114 * p.B;
            }
        return g;
    }

    // ========= DCT (rectangular-capable) =========
    static double[,] Dct2D(double[,] f) // supports HxW
    {
        int H = f.GetLength(0), W = f.GetLength(1);

        var (cosW, alphaW) = MakeDctBasis(W);
        var (cosH, alphaH) = MakeDctBasis(H);

        // rows
        var temp = new double[H, W];
        var row = new double[W];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++) row[x] = f[y, x];
            var dctRow = Dct1D(row, alphaW, cosW);
            for (int x = 0; x < W; x++) temp[y, x] = dctRow[x];
        }

        // cols
        var result = new double[H, W];
        var col = new double[H];
        for (int x = 0; x < W; x++)
        {
            for (int y = 0; y < H; y++) col[y] = temp[y, x];
            var dctCol = Dct1D(col, alphaH, cosH);
            for (int y = 0; y < H; y++) result[y, x] = dctCol[y];
        }
        return result;
    }

    static (double[,] cos, double[] alpha) MakeDctBasis(int N)
    {
        var cosTable = new double[N, N];
        for (int n = 0; n < N; n++)
            for (int k = 0; k < N; k++)
                cosTable[n, k] = Math.Cos(Math.PI * (n + 0.5) * k / N);

        var alpha = new double[N];
        double s = Math.Sqrt(2.0 / N);
        for (int k = 0; k < N; k++) alpha[k] = s;
        alpha[0] = Math.Sqrt(1.0 / N);
        return (cosTable, alpha);
    }

    static double[] Dct1D(double[] input, double[] alpha, double[,] cosTable)
    {
        int N = input.Length;
        var output = new double[N];
        for (int k = 0; k < N; k++)
        {
            double sum = 0.0;
            for (int n = 0; n < N; n++)
                sum += input[n] * cosTable[n, k];
            output[k] = alpha[k] * sum;
        }
        return output;
    }

    // ========= Pattern / positions I/O =========
    static int[] GetChannelsFromPattern(string pattern)
    {
        return pattern.ToUpper() switch
        {
            "R" => new[] { 0 },
            "G" => new[] { 1 },
            "B" => new[] { 2 },
            "RG" => new[] { 0, 1 },
            "GB" => new[] { 1, 2 },
            "BR" => new[] { 2, 0 },
            _ => new[] { 0, 1 }
        };
    }

    static void WritePositions(string path, List<(int y, int x, int channel)> positions)
    {
        using var sw = new StreamWriter(path);
        sw.WriteLine("# Content-aware positions (Block-DCT AC energy). Format: Y X Channel");
        foreach (var (y, x, ch) in positions)
            sw.WriteLine($"{y} {x} {ch}");
    }

    static List<(int y, int x, int channel)> ReadPositions(string path)
    {
        var positions = new List<(int y, int x, int channel)>();
        foreach (var line in File.ReadAllLines(path))
        {
            var t = line.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith("#")) continue;
            var parts = t.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            int y = int.Parse(parts[0]);
            int x = int.Parse(parts[1]);
            int ch = int.Parse(parts[2]);
            positions.Add((y, x, ch));
        }
        return positions;
    }

    static int UniquePixelCount(List<(int y, int x, int channel)> positions)
    {
        var set = new HashSet<(int y, int x)>();
        foreach (var (y, x, _) in positions) set.Add((y, x));
        return set.Count;
    }

    // ========= Binary mask (black = selected, white = unselected) =========
    static void CreateBinaryMaskFromPositions(string sourceImgPath, string posTxt, string outMaskPath, int dotSize = 1)
    {
        using var src = Img.Load<Rgba32>(sourceImgPath);
        int h = src.Height, w = src.Width;

        // Start white
        using var mask = new Image<Rgba32>(w, h, new Rgba32(255, 255, 255, 255));
        var uniq = new HashSet<(int y, int x)>();
        foreach (var (y, x, _) in ReadPositions(posTxt))
            if (y >= 0 && y < h && x >= 0 && x < w)
                uniq.Add((y, x));

        int r = Math.Max(0, dotSize / 2);
        foreach (var (y, x) in uniq)
        {
            int y0 = Math.Max(0, y - r), y1 = Math.Min(h - 1, y + r);
            int x0 = Math.Max(0, x - r), x1 = Math.Min(w - 1, x + r);
            for (int yy = y0; yy <= y1; yy++)
                for (int xx = x0; xx <= x1; xx++)
                    mask[xx, yy] = new Rgba32(0, 0, 0, 255); // black = selected
        }

        mask.Save(outMaskPath);
        Console.WriteLine($"Binary mask saved: {outMaskPath} (black=selected)");
    }

    // ========= LSB embed/extract =========
    static IEnumerable<int> BytesToBits(byte[] data)
    {
        foreach (var b in data)
            for (int i = 7; i >= 0; i--)
                yield return (b >> i) & 1;
    }

    static byte[] BitsToBytes(IEnumerable<int> bits)
    {
        var bitList = bits.ToList();
        int byteCount = (bitList.Count + 7) / 8;
        var output = new byte[byteCount];
        int bi = 0;
        for (int i = 0; i < byteCount; i++)
        {
            byte val = 0;
            for (int j = 0; j < 8 && bi < bitList.Count; j++, bi++)
                val = (byte)((val << 1) | (bitList[bi] & 1));
            output[i] = val;
        }
        return output;
    }

    static byte SetLSB(byte channel, int bit) => (byte)((channel & 0xFE) | (bit & 1));
    static int GetLSB(byte channel) => channel & 1;

    static void EmbedBitsIntoImage(string inPath, IEnumerable<int> bits, List<(int y, int x, int channel)> positions, string outPath)
    {
        using var img = Img.Load<Rgba32>(inPath);
        int h = img.Height, w = img.Width;

        var bitList = bits.ToList();
        int capacity = positions.Count;
        if (bitList.Count > capacity)
            throw new Exception($"Not enough capacity: need {bitList.Count} bits, have {capacity} bits.");

        int bi = 0;
        foreach (var (y, x, ch) in positions)
        {
            if (bi >= bitList.Count) break;
            if (y < 0 || y >= h || x < 0 || x >= w) continue;

            var p = img[x, y];
            byte nv = SetLSB(ch switch { 0 => p.R, 1 => p.G, 2 => p.B, _ => p.R }, bitList[bi++]);
            switch (ch)
            {
                case 0: p.R = nv; break;
                case 1: p.G = nv; break;
                case 2: p.B = nv; break;
            }
            img[x, y] = p;
        }
        img.Save(outPath);
    }

    static List<int> ExtractBitsFromImage(string inPath, int bitCount, List<(int y, int x, int channel)> positions)
    {
        using var img = Img.Load<Rgba32>(inPath);
        int h = img.Height, w = img.Width;

        var bits = new List<int>(bitCount);
        foreach (var (y, x, ch) in positions)
        {
            if (bits.Count >= bitCount) break;
            if (y < 0 || y >= h || x < 0 || x >= w) continue;

            var p = img[x, y];
            int b = GetLSB(ch switch { 0 => p.R, 1 => p.G, 2 => p.B, _ => p.R });
            bits.Add(b);
        }
        return bits;
    }

    // ========= Quality metrics =========
    static (double[,] R, double[,] G, double[,] B) LoadColorChannels(string path)
    {
        using var img = Img.Load<Rgba32>(path);
        int h = img.Height, w = img.Width;
        var R = new double[h, w];
        var G = new double[h, w];
        var B = new double[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var p = img[x, y];
                R[y, x] = p.R; G[y, x] = p.G; B[y, x] = p.B;
            }
        return (R, G, B);
    }

    static double ComputeMse(double[,] a, double[,] b)
    {
        int H = a.GetLength(0), W = a.GetLength(1);
        double sum = 0.0; long N = (long)H * W;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            { double d = a[y, x] - b[y, x]; sum += d * d; }
        return sum / N;
    }

    static double ComputePsnrFromMse(double mse, double maxVal = 255.0)
    {
        if (mse <= 0) return double.PositiveInfinity;
        return 10.0 * Math.Log10((maxVal * maxVal) / mse);
    }

    static double ComputeSsim(double[,] a, double[,] b)
    {
        int H = a.GetLength(0), W = a.GetLength(1);
        long N = (long)H * W;

        double meanA = 0, meanB = 0;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            { meanA += a[y, x]; meanB += b[y, x]; }
        meanA /= N; meanB /= N;

        double varA = 0, varB = 0, covAB = 0;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                double da = a[y, x] - meanA, db = b[y, x] - meanB;
                varA += da * da; varB += db * db; covAB += da * db;
            }
        varA /= N; varB /= N; covAB /= N;

        double L = 255.0, k1 = 0.01, k2 = 0.03;
        double C1 = (k1 * L) * (k1 * L), C2 = (k2 * L) * (k2 * L);

        double num = (2 * meanA * meanB + C1) * (2 * covAB + C2);
        double den = (meanA * meanA + meanB * meanB + C1) * (varA + varB + C2);
        return num / den;
    }

    static void RunQualityMetrics(string refImg, string testImg)
    {
        var grayRef = LoadGrayscale(refImg);
        var grayTest = LoadGrayscale(testImg);
        double mseGray = ComputeMse(grayRef, grayTest);
        double psnrGray = ComputePsnrFromMse(mseGray);
        double ssimGray = ComputeSsim(grayRef, grayTest);

        var (R1, G1, B1) = LoadColorChannels(refImg);
        var (R2, G2, B2) = LoadColorChannels(testImg);

        double mseR = ComputeMse(R1, R2), mseG = ComputeMse(G1, G2), mseB = ComputeMse(B1, B2);
        double psnrR = ComputePsnrFromMse(mseR), psnrG = ComputePsnrFromMse(mseG), psnrB = ComputePsnrFromMse(mseB);
        double ssimR = ComputeSsim(R1, R2), ssimG = ComputeSsim(G1, G2), ssimB = ComputeSsim(B1, B2);

        double avgMse = (mseR + mseG + mseB) / 3.0;
        double avgPsnr = (psnrR + psnrG + psnrB) / 3.0;
        double avgSsim = (ssimR + ssimG + ssimB) / 3.0;

        Console.WriteLine("== QUALITY (Stego vs Original) ==");
        Console.WriteLine($"   Grayscale:  MSE={mseGray:F6}, PSNR={psnrGray:F3} dB, SSIM={ssimGray:F6}");
        Console.WriteLine($"   RGB MSE:    [{mseR:F6}, {mseG:F6}, {mseB:F6}]");
        Console.WriteLine($"   RGB PSNR:   [{psnrR:F3} dB, {psnrG:F3} dB, {psnrB:F3} dB]");
        Console.WriteLine($"   RGB SSIM:   [{ssimR:F6}, {ssimG:F6}, {ssimB:F6}]");
        Console.WriteLine($"   Overall avg: MSE={avgMse:F6}, PSNR={avgPsnr:F3} dB, SSIM={avgSsim:F6}");
        Console.WriteLine();
    }

    // ========= Misc =========
    static double GetAverageChannels(string[] patterns)
        => patterns.Select(p => GetChannelsFromPattern(p).Length).Average();
}
