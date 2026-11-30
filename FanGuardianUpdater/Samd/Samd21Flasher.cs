using System.Buffers.Binary;
using System.IO;
using System.IO.Ports;
using System.Text;

namespace FanGuardianWpf.Samd
{
    public class SamdFlashException : Exception
    {
        public SamdFlashException(string message) : base(message) { }
    }

    /// <summary>
    /// Native flasher for the ATSAMD21G18 (FanGuardian Controller) via the SAM-BA bootloader,
    ///
    /// SAM-BA commands used (binary mode):
    ///   V#              version query
    ///   N#              enter binary mode
    ///   W{addr},{val}#  write 32-bit word (no response)
    ///   w{addr},4#      read 32-bit word (4 bytes back)
    ///   R{addr},{len}#  read block (len bytes back)
    ///
    /// Flash is programmed by driving the NVM controller directly:
    /// per row (256 B) ERASE_ROW, per page (64 B) fill the page buffer with 16 word writes, then WRITE_PAGE.
    /// </summary>
    public sealed class Samd21Flasher : IDisposable
    {
        // Application starts after the 8 KB bootloader
        public const uint APP_START = 0x2000;
        const uint FLASH_SIZE = 256 * 1024;
        const uint SRAM_START = 0x20000000;
        const uint SRAM_SIZE = 32 * 1024;

        const int PAGE_SIZE = 64;
        const int PAGES_PER_ROW = 4;
        const int ROW_SIZE = PAGE_SIZE * PAGES_PER_ROW; // 256

        // DSU / NVM controller registers
        const uint DSU_DID = 0x41002018;
        const uint NVM_CTRLA = 0x41004000;
        const uint NVM_INTFLAG = 0x41004014;
        const uint NVM_ADDR = 0x4100401C;
        const uint CMD_ERASE_ROW = 0xA502;
        const uint CMD_WRITE_PAGE = 0xA504;

        // Cortex-M0+ AIRCR: SYSRESETREQ
        const uint SCB_AIRCR = 0xE000ED0C;
        const uint AIRCR_SYSRESET = 0x05FA0004;

        readonly SerialPort _port;
        readonly Action<string> _log;

        public Samd21Flasher(string portName, Action<string> log)
        {
            _log = log;
            _port = new SerialPort(portName, 115200, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = 2000,
                WriteTimeout = 5000,
                DtrEnable = false,
                RtsEnable = false,
            };
        }

        public void Dispose()
        {
            try { if (_port.IsOpen) _port.Close(); } catch { }
            _port.Dispose();
        }

        /// <summary>Erase application flash, write, verify and reset. The device must already be in the bootloader.</summary>
        public void FlashFile(string path, IProgress<int>? progress = null, CancellationToken ct = default)
        {
            byte[] firmware = File.ReadAllBytes(path);
            ValidateImage(firmware);

            Connect();

            uint did = ReadWord(DSU_DID);
            if ((did >> 16) != 0x1001)
                throw new SamdFlashException($"Connected chip is not a SAMD21 (DSU DID 0x{did:X8}).");
            _log($"Chip is SAMD21 (DID 0x{did:X8}).");

            EraseApplication(ct);
            Write(firmware, progress, ct);
            Verify(firmware, ct);

            _log("Resetting...");
            try { WriteWord(SCB_AIRCR, AIRCR_SYSRESET); } catch { /* port disappears on reset */ }
        }

        /// <summary>
        /// Refuse files that are obviously not a SAMD21 application linked at 0x2000, before touching flash.
        /// Word 0 of the vector table is the initial stack pointer (must be in SRAM),
        /// word 1 the reset handler (must be inside the application area, Thumb bit set).
        /// </summary>
        static void ValidateImage(byte[] fw)
        {
            if (fw.Length < 8)
                throw new SamdFlashException("Firmware file is too small.");
            if (fw.Length > FLASH_SIZE - APP_START)
                throw new SamdFlashException($"Firmware is too large ({fw.Length} bytes, max {FLASH_SIZE - APP_START}).");

            uint sp = BinaryPrimitives.ReadUInt32LittleEndian(fw.AsSpan(0));
            uint reset = BinaryPrimitives.ReadUInt32LittleEndian(fw.AsSpan(4));
            if (sp < SRAM_START || sp > SRAM_START + SRAM_SIZE)
                throw new SamdFlashException($"Not a valid SAMD21 firmware (initial stack pointer 0x{sp:X8}).");
            if ((reset & 1) == 0 || reset < APP_START || reset >= APP_START + fw.Length)
                throw new SamdFlashException($"Firmware is not built for address 0x{APP_START:X} (reset vector 0x{reset:X8}).");
        }

        // ------------------------------------------------------------------
        // Flash operations
        // ------------------------------------------------------------------

        void EraseApplication(CancellationToken ct)
        {
            _log("Erasing flash...");
            WaitReady();
            for (uint addr = APP_START; addr < FLASH_SIZE; addr += ROW_SIZE)
            {
                ct.ThrowIfCancellationRequested();
                WriteWord(NVM_ADDR, addr / 2); // NVM ADDR is in 16-bit half-words
                WriteWord(NVM_CTRLA, CMD_ERASE_ROW);
                WaitReady();
            }
            _log("Erase done.");
        }

        void Write(byte[] firmware, IProgress<int>? progress, CancellationToken ct)
        {
            // Pad to a whole page with 0xFF (erased state)
            int padded = (firmware.Length + PAGE_SIZE - 1) / PAGE_SIZE * PAGE_SIZE;
            byte[] data = new byte[padded];
            Array.Fill(data, (byte)0xFF);
            Buffer.BlockCopy(firmware, 0, data, 0, firmware.Length);

            int totalPages = padded / PAGE_SIZE;
            _log($"Writing {firmware.Length} bytes ({totalPages} pages)...");

            int lastPct = -1;
            for (int page = 0; page < totalPages; page++)
            {
                ct.ThrowIfCancellationRequested();
                int off = page * PAGE_SIZE;
                uint pageAddr = APP_START + (uint)off;

                // 16 word writes fill the NVM page buffer
                for (int w = 0; w < PAGE_SIZE; w += 4)
                    WriteWord(pageAddr + (uint)w, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + w)));

                WriteWord(NVM_CTRLA, CMD_WRITE_PAGE);
                WaitReady(); // the INTFLAG read also acts as USB flow control

                int pct = (page + 1) * 100 / totalPages;
                if (pct != lastPct)
                {
                    progress?.Report(pct);
                    if (pct % 10 == 0) _log($"Writing... {pct}%");
                    lastPct = pct;
                }
            }
        }

        void Verify(byte[] firmware, CancellationToken ct)
        {
            _log("Verifying...");
            const int CHUNK = 32;
            for (int off = 0; off < firmware.Length; off += CHUNK)
            {
                ct.ThrowIfCancellationRequested();
                int len = Math.Min(CHUNK, firmware.Length - off);
                byte[] read = ReadBlock(APP_START + (uint)off, len);
                for (int i = 0; i < len; i++)
                {
                    if (read[i] != firmware[off + i])
                        throw new SamdFlashException(
                            $"Verify failed at 0x{APP_START + off + i:X8}: expected 0x{firmware[off + i]:X2}, read 0x{read[i]:X2}.");
                }
            }
            _log($"Verify successful ({firmware.Length} bytes).");
        }

        void WaitReady()
        {
            for (int i = 0; i < 200; i++)
            {
                if ((ReadWord(NVM_INTFLAG) & 1) != 0) return;
                Thread.Sleep(5);
            }
            throw new SamdFlashException("NVM controller not ready after 1 second.");
        }

        // ------------------------------------------------------------------
        // SAM-BA protocol
        // ------------------------------------------------------------------

        void Connect()
        {
            _log($"Connecting to {_port.PortName}...");
            _port.Open();
            Thread.Sleep(50);
            _port.DiscardInBuffer();
            _port.DiscardOutBuffer();

            WriteAscii("V#");
            Thread.Sleep(200);
            if (_port.BytesToRead == 0)
                throw new SamdFlashException("No response from the SAM-BA bootloader.");

            byte[] buf = new byte[Math.Min(_port.BytesToRead, 256)];
            int n = _port.Read(buf, 0, buf.Length);
            string version = Encoding.ASCII.GetString(buf, 0, n).Trim('\0', '\r', '\n', '>', ' ');
            _log($"Bootloader: {version}");

            WriteAscii("N#"); // binary mode
            Thread.Sleep(100);
            _port.DiscardInBuffer();
        }

        void WriteWord(uint addr, uint value) => WriteAscii($"W{addr:X8},{value:X8}#");

        uint ReadWord(uint addr)
        {
            _port.DiscardInBuffer();
            WriteAscii($"w{addr:X8},4#");
            return BinaryPrimitives.ReadUInt32LittleEndian(ReadExact(4));
        }

        byte[] ReadBlock(uint addr, int size)
        {
            _port.DiscardInBuffer();
            WriteAscii($"R{addr:X8},{(uint)size:X8}#");
            return ReadExact(size);
        }

        void WriteAscii(string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            _port.Write(b, 0, b.Length);
        }

        byte[] ReadExact(int count)
        {
            byte[] buf = new byte[count];
            int offset = 0;
            int deadline = Environment.TickCount + 3000;
            while (offset < count)
            {
                if (Environment.TickCount - deadline > 0)
                    throw new SamdFlashException($"Timed out waiting for the bootloader ({offset}/{count} bytes).");
                if (_port.BytesToRead > 0)
                    offset += _port.Read(buf, offset, count - offset);
                else
                    Thread.Sleep(1);
            }
            return buf;
        }
    }
}
