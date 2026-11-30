using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.IO.Ports;
using System.Security.Cryptography;

namespace FanGuardianWpf.Esp
{
    public class EspFlashException : Exception
    {
        public EspFlashException(string message) : base(message) { }
    }

    /// <summary>
    /// Minimal native flasher for the ESP32-S3 ROM serial bootloader, talking to the chip's
    /// built-in USB-Serial port
    ///
    /// Implements the subset of the Espressif serial protocol needed for "esptool write_flash 0x0 file":
    /// SLIP framing, SYNC, register read/write, SPI attach/params, compressed (deflate) flash write,
    /// MD5 verification and hard reset. It talks to the ROM loader directly (no flasher stub upload).
    /// Protocol reference: https://docs.espressif.com/projects/esptool/en/latest/esp32s3/advanced-topics/serial-protocol.html
    /// </summary>
    public sealed class Esp32S3Flasher : IDisposable
    {
        // --- Commands ---
        const byte CMD_FLASH_BEGIN = 0x02;
        const byte CMD_SYNC = 0x08;
        const byte CMD_WRITE_REG = 0x09;
        const byte CMD_READ_REG = 0x0A;
        const byte CMD_SPI_SET_PARAMS = 0x0B;
        const byte CMD_SPI_ATTACH = 0x0D;
        const byte CMD_FLASH_DEFL_BEGIN = 0x10;
        const byte CMD_FLASH_DEFL_DATA = 0x11;
        const byte CMD_SPI_FLASH_MD5 = 0x13;

        // --- ESP32-S3 constants ---
        const uint CHIP_DETECT_MAGIC_REG = 0x40001000;
        const uint ESP32S3_MAGIC = 0x9;
        const int FLASH_WRITE_SIZE = 0x400;          // ROM loader block size
        const uint FLASH_SIZE = 16 * 1024 * 1024;    // WT32-SC01 Plus: 16 MB flash

        const uint RTC_CNTL_BASE = 0x60008000;
        const uint RTC_CNTL_WDTCONFIG0_REG = RTC_CNTL_BASE + 0x98;
        const uint RTC_CNTL_WDTWPROTECT_REG = RTC_CNTL_BASE + 0xB0;
        const uint RTC_CNTL_SWD_CONF_REG = RTC_CNTL_BASE + 0xB4;
        const uint RTC_CNTL_SWD_WPROTECT_REG = RTC_CNTL_BASE + 0xB8;
        const uint RTC_CNTL_WDT_WKEY = 0x50D83AA1;
        const uint RTC_CNTL_SWD_WKEY = 0x8F1D312A;
        const uint RTC_CNTL_SWD_AUTO_FEED_EN = 1u << 31;

        // --- Timeouts ---
        static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);
        static readonly TimeSpan SyncTimeout = TimeSpan.FromMilliseconds(100);
        const double EraseSecondsPerMb = 30;
        const double WriteSecondsPerMb = 40;
        const double Md5SecondsPerMb = 8;

        const byte SLIP_END = 0xC0, SLIP_ESC = 0xDB, SLIP_ESC_END = 0xDC, SLIP_ESC_ESC = 0xDD;

        readonly SerialPort _port;
        readonly Action<string> _log;
        readonly byte[] _rxBuf = new byte[4096];
        int _rxLen, _rxPos;

        public Esp32S3Flasher(string portName, Action<string> log)
        {
            _log = log;
            _port = new SerialPort(portName, 115200) // baud is ignored by USB-Serial/JTAG
            {
                ReadTimeout = 50,
                WriteTimeout = 3000,
                Handshake = Handshake.None,
                DtrEnable = false,
                RtsEnable = false,
            };
        }

        public void Dispose()
        {
            try { if (_port.IsOpen) _port.Close(); } catch { }
            _port.Dispose();
        }

        /// <summary>Equivalent of "esptool write_flash &lt;address&gt; &lt;file&gt;" followed by a hard reset.</summary>
        public void FlashFile(string path, uint address, IProgress<int>? progress = null, CancellationToken ct = default)
        {
            byte[] image = File.ReadAllBytes(path);
            if (image.Length == 0) throw new EspFlashException("Firmware file is empty.");
            if (address + (ulong)image.Length > FLASH_SIZE) throw new EspFlashException("Firmware does not fit in flash.");

            _port.Open();
            Connect(ct);

            uint magic = ReadReg(CHIP_DETECT_MAGIC_REG);
            if (magic != ESP32S3_MAGIC)
                throw new EspFlashException($"Connected chip is not an ESP32-S3 (magic 0x{magic:X8}).");
            _log("Chip is ESP32-S3.");

            DisableWatchdogs();

            _log("Configuring flash...");
            // SPI_ATTACH: hspi_arg = 0 (default SPI pins) + 4 extra zero bytes for the ROM loader
            Command(CMD_SPI_ATTACH, new byte[8], 0, DefaultTimeout);
            // SPI_SET_PARAMS: id, total size, block size, sector size, page size, status mask
            Command(CMD_SPI_SET_PARAMS, Pack(0, FLASH_SIZE, 64 * 1024, 4 * 1024, 256, 0xFFFF), 0, DefaultTimeout);

            WriteCompressed(image, address, progress, ct);
            VerifyMd5(image, address);

            _log("Hard resetting via RTS pin...");
            HardReset();
        }

        // ------------------------------------------------------------------
        // Connection / reset
        // ------------------------------------------------------------------

        void Connect(CancellationToken ct)
        {
            _log($"Connecting to {_port.PortName}...");
            for (int attempt = 0; attempt < 7; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                UsbJtagSerialReset();
                DrainInput(TimeSpan.FromMilliseconds(100)); // discard ROM boot messages

                for (int i = 0; i < 5; i++)
                {
                    if (TrySync())
                    {
                        _log("Connected.");
                        return;
                    }
                }
            }
            throw new EspFlashException("Failed to connect to ESP32-S3: no response from the ROM bootloader.");
        }

        bool TrySync()
        {
            var data = new byte[36];
            data[0] = 0x07; data[1] = 0x07; data[2] = 0x12; data[3] = 0x20;
            for (int i = 4; i < data.Length; i++) data[i] = 0x55;

            try
            {
                Command(CMD_SYNC, data, 0, SyncTimeout);
                // The ROM answers a SYNC with several responses; throw the rest away.
                DrainInput(TimeSpan.FromMilliseconds(100));
                return true;
            }
            catch (Exception e) when (e is TimeoutException or EspFlashException)
            {
                return false;
            }
        }

        /// <summary>Reset into download mode. Same sequence esptool uses for USB-Serial/JTAG.</summary>
        void UsbJtagSerialReset()
        {
            SetRts(false); SetDtr(false); // idle
            Thread.Sleep(100);
            SetDtr(true); SetRts(false);  // GPIO0 low
            Thread.Sleep(100);
            SetRts(true); SetDtr(false); SetRts(true); // reset (via 1,1 rather than 0,0)
            Thread.Sleep(100);
            SetDtr(false); SetRts(false); // out of reset, boots into download mode
        }

        void HardReset()
        {
            SetDtr(false);
            SetRts(true);   // EN low
            Thread.Sleep(200);
            SetRts(false);  // run firmware
            Thread.Sleep(200);
        }

        void SetDtr(bool v) => _port.DtrEnable = v;
        void SetRts(bool v) => _port.RtsEnable = v;

        void DisableWatchdogs()
        {
            // Over USB-Serial/JTAG the RTC WDT and super watchdog keep running in download mode
            // and can reset the chip in the middle of a long erase/write.
            WriteReg(RTC_CNTL_WDTWPROTECT_REG, RTC_CNTL_WDT_WKEY);
            WriteReg(RTC_CNTL_WDTCONFIG0_REG, 0);
            WriteReg(RTC_CNTL_WDTWPROTECT_REG, 0);

            WriteReg(RTC_CNTL_SWD_WPROTECT_REG, RTC_CNTL_SWD_WKEY);
            WriteReg(RTC_CNTL_SWD_CONF_REG, ReadReg(RTC_CNTL_SWD_CONF_REG) | RTC_CNTL_SWD_AUTO_FEED_EN);
            WriteReg(RTC_CNTL_SWD_WPROTECT_REG, 0);
        }

        // ------------------------------------------------------------------
        // Flashing
        // ------------------------------------------------------------------

        void WriteCompressed(byte[] image, uint address, IProgress<int>? progress, CancellationToken ct)
        {
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                    z.Write(image, 0, image.Length);
                compressed = ms.ToArray();
            }

            int numBlocks = (compressed.Length + FLASH_WRITE_SIZE - 1) / FLASH_WRITE_SIZE;
            int eraseBlocks = (image.Length + FLASH_WRITE_SIZE - 1) / FLASH_WRITE_SIZE;
            uint eraseSize = (uint)(eraseBlocks * FLASH_WRITE_SIZE);

            _log($"Erasing {eraseSize} bytes at 0x{address:X8} (this can take a while)...");
            // ROM loader also takes an "encrypted" flag (0) as the 5th word on ESP32-S3.
            Command(CMD_FLASH_DEFL_BEGIN,
                    Pack(eraseSize, (uint)numBlocks, FLASH_WRITE_SIZE, address, 0),
                    0, PerMb(EraseSecondsPerMb, eraseSize));

            _log($"Writing {image.Length} bytes ({compressed.Length} compressed)...");
            // Rough upper bound on uncompressed bytes per block, for the per-block timeout.
            double ratio = (double)image.Length / compressed.Length;
            var blockTimeout = PerMb(WriteSecondsPerMb, (uint)(FLASH_WRITE_SIZE * ratio));

            int lastPct = -1;
            for (int seq = 0; seq < numBlocks; seq++)
            {
                ct.ThrowIfCancellationRequested();
                int offset = seq * FLASH_WRITE_SIZE;
                int len = Math.Min(FLASH_WRITE_SIZE, compressed.Length - offset);

                var payload = new byte[16 + len];
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0), (uint)len);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)seq);
                Buffer.BlockCopy(compressed, offset, payload, 16, len);

                uint checksum = Checksum(compressed.AsSpan(offset, len));
                Command(CMD_FLASH_DEFL_DATA, payload, checksum, blockTimeout);

                int pct = (seq + 1) * 100 / numBlocks;
                if (pct != lastPct)
                {
                    progress?.Report(pct);
                    if (pct % 10 == 0) _log($"Writing... {pct}%");
                    lastPct = pct;
                }
            }
            // Like esptool, FLASH_DEFL_END is not sent to the ROM loader: it would make the ROM
            // jump to the app immediately. A hard reset is done after verification instead.
        }

        void VerifyMd5(byte[] image, uint address)
        {
            _log("Verifying...");
            var resp = Command(CMD_SPI_FLASH_MD5, Pack(address, (uint)image.Length, 0, 0), 0,
                               PerMb(Md5SecondsPerMb, (uint)image.Length));

            string expected = Convert.ToHexString(MD5.HashData(image)).ToLowerInvariant();
            string actual;
            // ROM loader returns the digest as 32 hex characters; a stub would return 16 raw bytes.
            if (resp.Data.Length >= 32 + 2)
                actual = System.Text.Encoding.ASCII.GetString(resp.Data, 0, 32).ToLowerInvariant();
            else if (resp.Data.Length >= 16 + 2)
                actual = Convert.ToHexString(resp.Data, 0, 16).ToLowerInvariant();
            else
                throw new EspFlashException("Invalid MD5 response from the bootloader.");

            if (actual != expected)
                throw new EspFlashException($"Verification failed: flash MD5 {actual}, expected {expected}.");
            _log("Hash of data verified.");
        }

        uint ReadReg(uint addr) => Command(CMD_READ_REG, Pack(addr), 0, DefaultTimeout).Value;

        void WriteReg(uint addr, uint value) =>
            Command(CMD_WRITE_REG, Pack(addr, value, 0xFFFFFFFF, 0), 0, DefaultTimeout);

        // ------------------------------------------------------------------
        // Protocol
        // ------------------------------------------------------------------

        readonly record struct Response(uint Value, byte[] Data);

        Response Command(byte op, byte[] data, uint checksum, TimeSpan timeout)
        {
            var pkt = new byte[8 + data.Length];
            pkt[0] = 0x00; // request
            pkt[1] = op;
            BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(2), (ushort)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4), checksum);
            Buffer.BlockCopy(data, 0, pkt, 8, data.Length);
            WriteSlip(pkt);

            var deadline = DateTime.UtcNow + timeout;
            // Skip unrelated/stale frames (e.g. leftover SYNC replies) until we see ours.
            for (int i = 0; i < 100; i++)
            {
                byte[] frame = ReadSlip(deadline);
                if (frame.Length < 8 || frame[0] != 0x01 || frame[1] != op) continue;

                int size = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(2));
                uint value = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4));
                byte[] body = frame.AsSpan(8, Math.Min(size, frame.Length - 8)).ToArray();

                // ESP32-S3 ROM appends 4 status bytes (stub would append 2): status, error, 0, 0
                int statusLen = body.Length >= 4 ? 4 : 2;
                if (body.Length < 2) throw new EspFlashException($"Command 0x{op:X2}: response too short.");
                byte status = body[body.Length - statusLen];
                byte error = body[body.Length - statusLen + 1];
                if (status != 0)
                    throw new EspFlashException($"Command 0x{op:X2} failed: {ErrorText(error)} (0x{error:X2}).");

                return new Response(value, body);
            }
            throw new EspFlashException($"Command 0x{op:X2}: no matching response.");
        }

        static string ErrorText(byte code) => code switch
        {
            0x05 => "received message is invalid",
            0x06 => "failed to act on received message",
            0x07 => "invalid CRC in message",
            0x08 => "flash write error",
            0x09 => "flash read error",
            0x0A => "flash read length error",
            0x0B => "deflate error",
            _ => "unknown error",
        };

        void WriteSlip(byte[] pkt)
        {
            var buf = new List<byte>(pkt.Length + 16) { SLIP_END };
            foreach (byte b in pkt)
            {
                if (b == SLIP_END) { buf.Add(SLIP_ESC); buf.Add(SLIP_ESC_END); }
                else if (b == SLIP_ESC) { buf.Add(SLIP_ESC); buf.Add(SLIP_ESC_ESC); }
                else buf.Add(b);
            }
            buf.Add(SLIP_END);
            var arr = buf.ToArray();
            _port.Write(arr, 0, arr.Length);
        }

        byte[] ReadSlip(DateTime deadline)
        {
            // Wait for frame start, ignoring any non-SLIP text (ROM boot log).
            while (ReadByte(deadline) != SLIP_END) { }

            var frame = new List<byte>(64);
            while (true)
            {
                byte b = ReadByte(deadline);
                if (b == SLIP_END)
                {
                    if (frame.Count == 0) continue; // back-to-back END bytes
                    return frame.ToArray();
                }
                if (b == SLIP_ESC)
                {
                    byte e = ReadByte(deadline);
                    frame.Add(e switch
                    {
                        SLIP_ESC_END => SLIP_END,
                        SLIP_ESC_ESC => SLIP_ESC,
                        _ => throw new EspFlashException($"Invalid SLIP escape 0x{e:X2}."),
                    });
                }
                else frame.Add(b);
            }
        }

        byte ReadByte(DateTime deadline)
        {
            while (_rxPos >= _rxLen)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for the bootloader.");
                // Poll instead of relying on ReadTimeout, so an idle port doesn't throw on every wait.
                if (_port.BytesToRead > 0)
                {
                    _rxLen = _port.Read(_rxBuf, 0, Math.Min(_port.BytesToRead, _rxBuf.Length));
                    _rxPos = 0;
                }
                else Thread.Sleep(1);
            }
            return _rxBuf[_rxPos++];
        }

        void DrainInput(TimeSpan duration)
        {
            var until = DateTime.UtcNow + duration;
            while (DateTime.UtcNow < until)
            {
                if (_port.BytesToRead > 0) _port.Read(_rxBuf, 0, Math.Min(_port.BytesToRead, _rxBuf.Length));
                else Thread.Sleep(1);
            }
            _rxLen = _rxPos = 0;
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        static byte[] Pack(params uint[] words)
        {
            var b = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(i * 4), words[i]);
            return b;
        }

        static uint Checksum(ReadOnlySpan<byte> data)
        {
            byte c = 0xEF;
            foreach (byte b in data) c ^= b;
            return c;
        }

        static TimeSpan PerMb(double secondsPerMb, uint bytes)
        {
            var t = TimeSpan.FromSeconds(secondsPerMb * bytes / 1e6);
            return t < DefaultTimeout ? DefaultTimeout : t;
        }
    }
}
