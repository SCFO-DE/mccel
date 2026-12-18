using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using userspace_backend;

namespace RawAccel.Terminal.Tests;

/// <summary>Key and mouse records exactly as Windows delivers them (20 raw bytes each).</summary>
[TestClass]
public class InputTests
{
    private static byte[] KeyRecord(ushort vk, ushort scan, char ch, uint control = 0, bool down = true, ushort repeat = 1)
    {
        var b = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(b, 1);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), down ? 1 : 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), repeat);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), vk);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(12), scan);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(14), ch);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), control);
        return b;
    }

    private static ConsoleKeyInfo One(byte[] raw) => (ConsoleKeyInfo)Input.Decode(raw).Single();

    [DataTestMethod]
    [DataRow((ushort)0x53, (ushort)0x1F, 's')]      // was read as 0x1F
    [DataRow((ushort)0x35, (ushort)0x06, '5')]
    [DataRow((ushort)0xBD, (ushort)0x35, '-')]      // was read as '5'
    [DataRow((ushort)0x20, (ushort)0x39, ' ')]      // was read as '9'
    [DataRow((ushort)0x6E, (ushort)0x53, ',')]      // German number pad
    [DataRow((ushort)0x08, (ushort)0x0E, '\b')]
    [DataRow((ushort)0x2E, (ushort)0x53, '\0')]     // Delete
    [DataRow((ushort)0x26, (ushort)0x48, '\0')]     // Up
    public void Keys_AreReadFromTheRightBytes(ushort vk, ushort scan, char ch)
    {
        var k = One(KeyRecord(vk, scan, ch));
        Assert.AreEqual((ConsoleKey)vk, k.Key);
        Assert.AreEqual(ch, k.KeyChar);
    }

    [TestMethod]
    public void Releases_Repeats_Modifiers()
    {
        Assert.AreEqual(0, Input.Decode(KeyRecord(0x41, 0x1E, 'a', down: false)).Count);
        Assert.AreEqual(3, Input.Decode(KeyRecord(0x41, 0x1E, 'a', repeat: 3)).Count);
        Assert.AreEqual(ConsoleModifiers.Control, One(KeyRecord(0x5A, 0x2C, '\x1a', control: 0x08)).Modifiers);
        Assert.AreEqual(ConsoleModifiers.Shift, One(KeyRecord(0x31, 0x02, '!', control: 0x10)).Modifiers);
    }

    [TestMethod]
    public void Click_IsReadFromTheRightBytes()
    {
        var b = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(b, 2);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(4), 41);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(6), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), 1);
        var m = (MouseInput)Input.Decode(b).Single();
        Assert.AreEqual(new MouseInput(MouseKind.Down, 41, 12, true, false, 0, false), m);
    }

    [TestMethod]
    public void RealKeyRecords_EditAValue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rawaccel-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".legacy-imported"), "test");
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", dir);
        try
        {
            var engine = new Engine(Program.Compose(quiet: true, noDriver: true).Item1) { SignInAsked = true };
            var ui = new Ui(engine, new RawMouse());
            string Sens() => engine.CurveItems().First(i => !i.Header && i.Label == "Sensitivity").Get();
            void Type(params byte[][] keys) { foreach (var k in keys) foreach (ConsoleKeyInfo e in Input.Decode(k)) ui.Press(e); }
            byte[] enter = KeyRecord(0x0D, 0x1C, '\r'), back = KeyRecord(0x08, 0x0E, '\b'), one = KeyRecord(0x31, 0x02, '1'), comma = KeyRecord(0x6E, 0x53, ','), two = KeyRecord(0x32, 0x03, '2'), three = KeyRecord(0x33, 0x04, '3');

            Type(back, one, comma, two, three, back, enter);     // clear, 1,23, backspace, Enter
            Assert.AreEqual("1.2", Sens());
            Type(KeyRecord(0x2E, 0x53, '\0'), one, enter);       // Delete clears
            Assert.AreEqual("1", Sens());
            Type(KeyRecord(0x20, 0x39, ' '), KeyRecord(0x53, 0x1F, 's'));
            Assert.AreEqual("1", Sens(), "space and letters change no value");
            Assert.IsFalse(ui.Snapshot("curve", 160, 50).Contains("ESC CANCELS"), "and open no field");
        }
        finally
        {
            Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", null);
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
