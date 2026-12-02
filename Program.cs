using System;
using System.Collections.Generic;
using System.IO;

namespace ww2ogg
{
    internal static class Program
    {
        private sealed class Options
        {
            public readonly InputQueue Inputs = new InputQueue();
            public string OutFilename;
            public string CodebooksFilename;
            public bool InlineCodebooks;
            public bool FullSetup;
            public bool Mp3;
            public bool Wav;
            public bool ListOnly;
            public bool Recursive;
            public ForcePacketFormat ForcePacketFormat = ForcePacketFormat.NoForcePacketFormat;
            private CodebookLibrary _sharedCodebooks;

            public CodebookLibrary GetCodebooks() => _sharedCodebooks ??= CodebookLibrary.Load(CodebooksFilename);

            public void ParseArgs(string[] argv)
            {
                bool setInput = false;
                for (int i = 0; i < argv.Length; i++)
                {
                    string arg = argv[i];

                    if (arg == "-o")
                    {
                        if (i + 1 >= argv.Length)
                        {
                            throw new ArgumentError("-o needs an option");
                        }

                        if (OutFilename != null)
                        {
                            throw new ArgumentError("only one output path at a time");
                        }

                        OutFilename = argv[++i];
                    }
                    else if (arg == "--queue")
                    {
                        if (i + 1 >= argv.Length)
                        {
                            throw new ArgumentError("--queue needs a list file");
                        }

                        Inputs.AddList(argv[++i]);
                        setInput = true;
                    }
                    else if (arg == "--recursive")
                    {
                        Recursive = true;
                    }
                    else if (arg == "--mp3")
                    {
                        if (Wav)
                        {
                            throw new ArgumentError("only one of --mp3 or --wav is allowed");
                        }

                        Mp3 = true;
                    }
                    else if (arg == "--wav")
                    {
                        if (Mp3)
                        {
                            throw new ArgumentError("only one of --mp3 or --wav is allowed");
                        }

                        Wav = true;
                    }
                    else if (arg == "--list")
                    {
                        ListOnly = true;
                    }
                    else if (arg == "--inline-codebooks")
                    {
                        // switch for inline codebooks
                        InlineCodebooks = true;
                    }
                    else if (arg == "--full-setup")
                    {
                        // early version with setup almost entirely intact
                        FullSetup = true;
                        InlineCodebooks = true;
                    }
                    else if (arg == "--mod-packets" || arg == "--no-mod-packets")
                    {
                        if (ForcePacketFormat != ForcePacketFormat.NoForcePacketFormat)
                        {
                            throw new ArgumentError("only one of --mod-packets or --no-mod-packets is allowed");
                        }

                        ForcePacketFormat = (arg == "--mod-packets")
                            ? ForcePacketFormat.ForceModPackets
                            : ForcePacketFormat.ForceNoModPackets;
                    }
                    else if (arg == "--pcb")
                    {
                        if (i + 1 >= argv.Length)
                        {
                            throw new ArgumentError("--pcb needs an option");
                        }

                        CodebooksFilename = argv[++i];
                    }
                    else
                    {
                        Inputs.Add(arg);
                        setInput = true;
                    }
                }

                if (!setInput)
                {
                    throw new ArgumentError("input name not specified");
                }
            }
        }

        private static void Usage()
        {
            Console.WriteLine();
            Console.WriteLine("usage: ww2ogg input.wem [-o output.ogg|output.opus|output.mp3|output.wav]");
            Console.WriteLine("                        [--inline-codebooks] [--full-setup]");
            Console.WriteLine("                        [--mod-packets | --no-mod-packets]");
            Console.WriteLine("                        [--pcb builtin:aotuv603|builtin:standard|file.bin]");
            Console.WriteLine("       ww2ogg input.pck|input.bnk [-o outdir] [--mp3|--wav] [--list] [other options above]");
            Console.WriteLine("       ww2ogg input1 input2 ... [-o outdir] [options]");
            Console.WriteLine("       ww2ogg directory [--recursive] [-o outdir] [options]");
            Console.WriteLine("       ww2ogg --queue paths.txt [--recursive] [-o outdir] [options]");
            Console.WriteLine();
        }

        private enum InputKind
        {
            Wem,
            Container
        }

        private static int Main(string[] args)
        {
            Console.WriteLine("Audiokinetic Wwise RIFF/RIFX Vorbis to Ogg Vorbis converter "
                + AppVersion.Current + " by hcs");
            Console.WriteLine();

            Options opt = new Options();

            try
            {
                opt.ParseArgs(args);
            }
            catch (ArgumentError ae)
            {
                Console.WriteLine(ae.Message);
                Usage();
                return 1;
            }

            var (files, failed, batch) = opt.Inputs.Expand(opt.Recursive, Console.WriteLine);
            if (!batch)
            {
                return failed == 0 ? RunInput(opt, files[0], false) : 1;
            }

            if (files.Count != 0 && opt.OutFilename != null && !opt.ListOnly)
            {
                try
                {
                    Directory.CreateDirectory(opt.OutFilename);
                }
                catch (Exception ex) when (IsInputFailure(ex))
                {
                    Console.WriteLine(new FileOpenError(opt.OutFilename).Message);
                    return 1;
                }
            }

            int succeeded = 0;
            for (int i = 0; i < files.Count; i++)
            {
                Console.WriteLine("[Job " + (i + 1) + "/" + files.Count + "] " + files[i]);
                try
                {
                    if (RunInput(opt, files[i], true) == 0) succeeded++;
                    else failed++;
                }
                catch (Exception ex) when (IsInputFailure(ex))
                {
                    Console.WriteLine("Failed: " + ex.Message);
                    failed++;
                }
            }

            Console.WriteLine("Queue complete: " + succeeded + " succeeded, " + failed + " failed.");
            return failed == 0 && succeeded != 0 ? 0 : 1;
        }

        private static bool IsInputFailure(Exception ex)
        {
            return ex is ParseError or FileOpenError or IOException or UnauthorizedAccessException
                or InvalidDataException or ArgumentException or InvalidOperationException
                or NotSupportedException or OverflowException or IndexOutOfRangeException or BitReader.OutOfBits;
        }

        private static int RunInput(Options opt, string inputPath, bool batch)
        {
            InputKind kind;
            try
            {
                kind = PeekKind(inputPath);
            }
            catch (FileOpenError fe)
            {
                Console.WriteLine(fe.Message);
                return 1;
            }

            if (kind == InputKind.Container)
            {
                return RunContainer(opt, inputPath, batch);
            }

            if (batch && opt.ListOnly) return 0;

            byte[] wemData;
            try
            {
                wemData = File.ReadAllBytes(inputPath);
            }
            catch (Exception)
            {
                Console.WriteLine(new FileOpenError(inputPath).Message);
                return 1;
            }

            bool isOpus = WwiseRiffOpus.IsOpusWem(wemData);

            string defaultExt = DefaultExt(opt, isOpus);
            string outputPath = opt.OutFilename;
            if (batch)
            {
                outputPath = GetUnusedPath(BatchOutputDirectory(opt, inputPath),
                    Path.GetFileNameWithoutExtension(inputPath), defaultExt);
            }
            else if (outputPath == null)
            {
                outputPath = Path.ChangeExtension(inputPath, defaultExt);
                if (InputQueue.PathComparer.Equals(outputPath, inputPath))
                {
                    outputPath += "_conv" + defaultExt;
                }
            }

            try
            {
                Console.WriteLine("Input: " + inputPath);
                Console.WriteLine("Output: " + outputPath);

                CodebookLibrary shared =
                    (!isOpus && !opt.InlineCodebooks)
                        ? opt.GetCodebooks()
                        : null;

                ConvertToOutput(wemData, inputPath, outputPath, opt, shared, isOpus, true, batch);

                Console.WriteLine("Done!");
                Console.WriteLine();
            }
            catch (FileOpenError fe)
            {
                Console.WriteLine(fe.Message);
                return 1;
            }
            catch (ParseError pe)
            {
                Console.WriteLine(pe.Message);
                return 1;
            }

            return 0;
        }

        private static string DefaultExt(Options opt, bool isOpus)
        {
            if (opt.Wav) return ".wav";
            if (opt.Mp3) return ".mp3";
            return isOpus ? ".opus" : ".ogg";
        }

        private static string BatchOutputDirectory(Options opt, string inputPath)
        {
            return opt.OutFilename ?? Path.GetDirectoryName(Path.GetFullPath(inputPath));
        }

        private static string GetUnusedPath(string directory, string stem, string extension)
        {
            string path = Path.Combine(directory, stem + extension);
            for (int suffix = 2; Path.Exists(path); suffix++)
            {
                path = Path.Combine(directory, stem + "_" + suffix + extension);
            }
            return path;
        }

        private static bool IsWavTarget(string path)
        {
            return path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsMp3Target(string path)
        {
            return path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
        }

        private static void ConvertToOutput(byte[] wemData, string wemName, string outPath,
            Options opt, CodebookLibrary shared, bool isOpus, bool printInfo, bool batch)
        {
            if (!batch)
            {
                ConvertWem(wemData, wemName, outPath, opt, shared, isOpus, printInfo);
                return;
            }

            // Commit queued output only after conversion succeeds.
            string tempPath = Path.Combine(Path.GetDirectoryName(outPath),
                ".ww2ogg-" + Path.GetRandomFileName() + Path.GetExtension(outPath));
            try
            {
                ConvertWem(wemData, wemName, tempPath, opt, shared, isOpus, printInfo);
                File.Move(tempPath, outPath);
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }

        // Converts one standalone or embedded WEM to the requested output:
        //  - Opus WEM: the embedded Ogg Opus stream is written verbatim as
        //    .opus/.ogg, or decoded with Concentus for .wav/.mp3
        //  - Vorbis WEM: original ww2ogg path (Ogg Vorbis, then NVorbis decode
        //    for .wav/.mp3)
        private static void ConvertWem(byte[] wemData, string wemName, string outPath,
            Options opt, CodebookLibrary shared, bool isOpus, bool printInfo)
        {
            if (isOpus)
            {
                WwiseRiffOpus opus = new WwiseRiffOpus(wemData, wemName);
                if (printInfo) opus.PrintInfo();

                if (IsWavTarget(outPath) || IsMp3Target(outPath))
                {
                    if (printInfo)
                    {
                        Console.WriteLine(IsMp3Target(outPath)
                            ? "Decoding Opus and encoding MP3 "
                                + Mp3Converter.DefaultBitRate + " kbps..."
                            : "Decoding Opus to WAV (16-bit PCM, 48 kHz)...");
                    }

                    OpusConverter.PcmResult pcm =
                        OpusConverter.DecodeOggOpus(opus.GetOggData());

                    using (FileStream outStream = CreateOutFile(outPath))
                    {
                        if (IsMp3Target(outPath))
                        {
                            Mp3Converter.EncodePcmToMp3(
                                pcm.Pcm16, pcm.Channels, pcm.SampleRate, outStream);
                        }
                        else
                        {
                            WavConverter.WritePcmWav(
                                outStream, pcm.Pcm16, pcm.Channels, pcm.SampleRate);
                        }
                    }
                }
                else
                {
                    using (FileStream outStream = CreateOutFile(outPath))
                    {
                        opus.GenerateOgg(outStream);
                    }
                }

                return;
            }

            WwiseRiffVorbis ww = new WwiseRiffVorbis(
                wemData,
                wemName,
                opt.CodebooksFilename,
                opt.InlineCodebooks,
                opt.FullSetup,
                opt.ForcePacketFormat,
                shared);

            if (printInfo)
            {
                ww.PrintInfo();

                if (IsMp3Target(outPath))
                {
                    Console.WriteLine("Encoding MP3 " + Mp3Converter.DefaultBitRate + " kbps...");
                }
                else if (IsWavTarget(outPath))
                {
                    Console.WriteLine("Decoding WAV (16-bit PCM)...");
                }
            }

            bool wantMp3 = IsMp3Target(outPath);
            bool wantWav = IsWavTarget(outPath);

            if (!wantMp3 && !wantWav)
            {
                using (FileStream of = CreateOutFile(outPath))
                {
                    ww.GenerateOgg(of);
                }
                return;
            }

            using (MemoryStream oggStream = new MemoryStream())
            {
                ww.GenerateOgg(oggStream);

                using (FileStream outStream = CreateOutFile(outPath))
                {
                    if (wantMp3)
                    {
                        Mp3Converter.ConvertOggToMp3(oggStream, outStream);
                    }
                    else
                    {
                        WavConverter.ConvertOggToWav(oggStream, outStream);
                    }
                }
            }
        }

        private static FileStream CreateOutFile(string filename)
        {
            try
            {
                return File.Create(filename);
            }
            catch (Exception)
            {
                throw new FileOpenError(filename);
            }
        }

        // Classifies the input from its contents: standalone WEM or Wwise
        // pck/bnk container.
        private static InputKind PeekKind(string filename)
        {
            byte[] head;
            try
            {
                using (FileStream fs = new FileStream(
                    filename, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    head = new byte[4];
                    int got = 0;
                    while (got < head.Length)
                    {
                        int n = fs.Read(head, got, head.Length - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    if (got < head.Length)
                    {
                        byte[] small = new byte[got];
                        Buffer.BlockCopy(head, 0, small, 0, got);
                        head = small;
                    }
                }
            }
            catch (Exception)
            {
                throw new FileOpenError(filename);
            }

            if (head.Length >= 4)
            {
                if ((head[0] == (byte)'A' && head[1] == (byte)'K'
                        && head[2] == (byte)'P' && head[3] == (byte)'K')
                    || (head[0] == (byte)'B' && head[1] == (byte)'K'
                        && head[2] == (byte)'H' && head[3] == (byte)'D'))
                {
                    return InputKind.Container;
                }
            }

            return InputKind.Wem;
        }

        // Extract every WEM from a .pck/.bnk and convert each one to a separate
        // .ogg (default), .mp3 (--mp3) or .wav (--wav) file in the output dir.
        private static int RunContainer(Options opt, string inputPath, bool batch)
        {
            Console.WriteLine("Input: " + inputPath + " (Wwise pck/bnk container)");

            byte[] containerData;
            try
            {
                containerData = File.ReadAllBytes(inputPath);
            }
            catch (Exception)
            {
                Console.WriteLine(new FileOpenError(inputPath).Message);
                return 1;
            }

            List<WemEntry> entries;
            try
            {
                entries = WwiseContainer.ListWems(containerData);
            }
            catch (ParseError pe)
            {
                Console.WriteLine(pe.Message);
                return 1;
            }

            Console.WriteLine(entries.Count + " WEM entries:");
            for (int i = 0; i < entries.Count; i++)
            {
                WemEntry e = entries[i];
                string tag = "?";
                if (e.Size >= 4 && e.Offset + 4 <= containerData.Length)
                {
                    tag = ((char)containerData[e.Offset] == 'R'
                        && (char)containerData[e.Offset + 1] == 'I'
                        && (char)containerData[e.Offset + 2] == 'F')
                        ? ((char)containerData[e.Offset + 3] == 'X' ? "RIFX" : "RIFF")
                        : "----";
                }
                Console.WriteLine("  [" + (i + 1) + "] " + (e.Name ?? "?")
                    + "  offset=" + e.Offset + "  size=" + e.Size + "  " + tag);
            }

            if (opt.ListOnly) return 0;

            string stem = Path.GetFileNameWithoutExtension(inputPath) + "_extracted";
            string outDir = batch ? GetUnusedPath(BatchOutputDirectory(opt, inputPath), stem, "")
                : opt.OutFilename ?? stem;

            try
            {
                Directory.CreateDirectory(outDir);
            }
            catch (Exception)
            {
                Console.WriteLine(new FileOpenError(outDir).Message);
                return 1;
            }

            Console.WriteLine("Output dir: " + outDir);

            // Probe entries in place and reuse the result when converting them.
            bool[] opusEntries = new bool[entries.Count];
            bool anyVorbis = false;
            for (int i = 0; i < entries.Count; i++)
            {
                WemEntry entry = entries[i];
                bool isOpus = WwiseRiffOpus.IsOpusWem(containerData.AsSpan((int)entry.Offset, (int)entry.Size));
                opusEntries[i] = isOpus;
                anyVorbis |= !isOpus;
            }

            // Opus WEMs do not need external codebooks.
            CodebookLibrary shared = null;
            if (anyVorbis && !opt.InlineCodebooks)
            {
                try
                {
                    shared = opt.GetCodebooks();
                }
                catch (FileOpenError fe)
                {
                    Console.WriteLine(fe.Message);
                    return 1;
                }
                catch (ParseError pe)
                {
                    Console.WriteLine(pe.Message);
                    return 1;
                }
            }

            int ok = 0, skipped = 0;

            for (int i = 0; i < entries.Count; i++)
            {
                WemEntry entry = entries[i];
                string wemName = entry.Name ?? ("embedded_" + i + ".wem");

                byte[] wemData = new byte[entry.Size];
                Buffer.BlockCopy(containerData, (int)entry.Offset, wemData, 0, (int)entry.Size);

                bool entryOpus = opusEntries[i];
                string ext = DefaultExt(opt, entryOpus);
                string name = Path.GetFileNameWithoutExtension(wemName);
                string outPath = batch ? GetUnusedPath(outDir, name, ext) : Path.Combine(outDir, name + ext);

                Console.Write("[" + (i + 1) + "/" + entries.Count + "] " + wemName
                    + (entryOpus ? " (Opus)" : "") + " ... ");

                try
                {
                    ConvertToOutput(wemData, wemName, outPath, opt, shared, entryOpus, false, batch);

                    Console.WriteLine("OK");
                    ok++;
                }
                catch (ParseError pe)
                {
                    // unsupported codec / corrupt embedded entry
                    Console.WriteLine("skipped (" + pe.Message + ")");
                    skipped++;
                }
                catch (Exception ex) when (batch && IsInputFailure(ex))
                {
                    Console.WriteLine("skipped (" + ex.Message + ")");
                    skipped++;
                }
            }

            Console.WriteLine();
            Console.WriteLine("Done! " + ok + " converted, " + skipped + " skipped.");
            return ok == 0 || (batch && skipped != 0) ? 1 : 0;
        }
    }
}
