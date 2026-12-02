// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text;
using Honua.Mobile.Sdk.Sensors.Nfc;

namespace Honua.Mobile.Sdk.Tests.Sensors;

public sealed class NfcPayloadTests
{
    // ---- NDEF parsing ------------------------------------------------------

    [Fact]
    public void Parses_an_ndef_text_record()
    {
        // status byte: UTF-8, lang length 2 ("en"); then "ASSET-42".
        var lang = "en"u8;
        var text = "ASSET-42"u8;
        var payload = new byte[1 + lang.Length + text.Length];
        payload[0] = (byte)lang.Length;
        lang.CopyTo(payload.AsSpan(1));
        text.CopyTo(payload.AsSpan(1 + lang.Length));

        var record = BuildShortRecord(tnf: 0x01, type: (byte)'T', payload, messageBegin: true, messageEnd: true);
        var tag = NdefParser.Parse(record, tagId: "04A1B2C3");

        Assert.Equal("ASSET-42", tag.Text);
        Assert.Equal("en", tag.Records[0].LanguageCode);
        Assert.Equal("04A1B2C3", tag.TagId);
    }

    [Fact]
    public void Parses_a_utf16_ndef_text_record()
    {
        var lang = "en"u8;
        var text = Encoding.BigEndianUnicode.GetBytes("VALVE-9");
        var payload = new byte[1 + lang.Length + text.Length];
        payload[0] = (byte)(0x80 | lang.Length);
        lang.CopyTo(payload.AsSpan(1));
        text.CopyTo(payload.AsSpan(1 + lang.Length));

        var record = BuildShortRecord(tnf: 0x01, type: (byte)'T', payload, messageBegin: true, messageEnd: true);
        var tag = NdefParser.Parse(record);

        Assert.Equal("VALVE-9", tag.Text);
        Assert.Equal("en", tag.Records[0].LanguageCode);
    }

    [Fact]
    public void Parses_utf16be_and_utf16le_ndef_text_records_with_bom_stripped()
    {
        var lang = "en"u8;

        var beText = Encoding.BigEndianUnicode.GetBytes("PUMP-BE");
        var bePayload = new byte[1 + lang.Length + 2 + beText.Length];
        bePayload[0] = (byte)(0x80 | lang.Length);
        lang.CopyTo(bePayload.AsSpan(1));
        bePayload[1 + lang.Length] = 0xFE;
        bePayload[2 + lang.Length] = 0xFF;
        beText.CopyTo(bePayload.AsSpan(3 + lang.Length));

        var beTag = NdefParser.Parse(BuildShortRecord(tnf: 0x01, type: (byte)'T', bePayload, true, true));
        Assert.Equal("PUMP-BE", beTag.Text);
        Assert.Equal("PUMP-BE", beTag.PrimaryValue);
        Assert.DoesNotContain('\uFEFF', beTag.Text!);

        var leText = Encoding.Unicode.GetBytes("PUMP-LE");
        var lePayload = new byte[1 + lang.Length + 2 + leText.Length];
        lePayload[0] = (byte)(0x80 | lang.Length);
        lang.CopyTo(lePayload.AsSpan(1));
        lePayload[1 + lang.Length] = 0xFF;
        lePayload[2 + lang.Length] = 0xFE;
        leText.CopyTo(lePayload.AsSpan(3 + lang.Length));

        var leTag = NdefParser.Parse(BuildShortRecord(tnf: 0x01, type: (byte)'T', lePayload, true, true));
        Assert.Equal("PUMP-LE", leTag.Text);
        Assert.Equal("PUMP-LE", leTag.PrimaryValue);
        Assert.DoesNotContain('\uFEFF', leTag.Text!);
    }

    [Fact]
    public void Parses_an_ndef_uri_record_with_prefix_expansion()
    {
        // URI identifier code 0x04 == "https://"; rest = "honua.io/a/42".
        var rest = "honua.io/a/42"u8;
        var payload = new byte[1 + rest.Length];
        payload[0] = 0x04;
        rest.CopyTo(payload.AsSpan(1));

        var record = BuildShortRecord(tnf: 0x01, type: (byte)'U', payload, messageBegin: true, messageEnd: true);
        var tag = NdefParser.Parse(record);

        Assert.Equal("https://honua.io/a/42", tag.Uri);
        Assert.Equal(NfcRecordKind.Uri, tag.Records[0].Kind);
    }

    [Fact]
    public void Parses_multi_record_ndef_message_including_other_records()
    {
        var textPayload = new byte[] { 0x02, (byte)'e', (byte)'n', (byte)'H', (byte)'i' };
        var uriPayload = new byte[] { 0x04, (byte)'h', (byte)'o', (byte)'n', (byte)'u', (byte)'a', (byte)'.', (byte)'i', (byte)'o' };
        var otherPayload = "custom-data"u8.ToArray();

        var r1 = BuildShortRecord(tnf: 0x01, type: (byte)'T', textPayload, messageBegin: true, messageEnd: false);
        var r2 = BuildShortRecord(tnf: 0x01, type: (byte)'U', uriPayload, messageBegin: false, messageEnd: false);
        var r3 = BuildShortRecord(tnf: 0x02, type: (byte)'X', otherPayload, messageBegin: false, messageEnd: true);

        var combined = new byte[r1.Length + r2.Length + r3.Length];
        r1.CopyTo(combined, 0);
        r2.CopyTo(combined, r1.Length);
        r3.CopyTo(combined, r1.Length + r2.Length);

        var tag = NdefParser.Parse(combined);

        Assert.Equal(3, tag.Records.Count);
        Assert.Equal("Hi", tag.Text);
        Assert.Equal("https://honua.io", tag.Uri);
        Assert.Equal(NfcRecordKind.Other, tag.Records[2].Kind);
        Assert.Equal("custom-data", tag.Records[2].Value);
    }

    [Fact]
    public void Parses_long_record_and_record_with_id_field()
    {
        // Header: MB(0x80) | ME(0x40) | IL(0x08) | TNF(0x01) — non-short 32-bit length + ID field.
        var payload = new byte[] { 0x00, (byte)'O', (byte)'K' };
        var id = "id1"u8;
        var message = new List<byte>
        {
            0x80 | 0x40 | 0x08 | 0x01,
            1, // type length
            0, 0, 0, (byte)payload.Length, // 32-bit payload length
            (byte)id.Length, // ID length
            (byte)'T', // type
        };
        message.AddRange(id.ToArray());
        message.AddRange(payload);

        var tag = NdefParser.Parse(message.ToArray());

        Assert.Equal("OK", tag.Text);
        Assert.Null(tag.Records[0].LanguageCode);
    }

    [Fact]
    public void Empty_ndef_message_returns_empty_payload()
    {
        var tag = NdefParser.Parse([], tagId: "04FF");

        Assert.Empty(tag.Records);
        Assert.Equal("04FF", tag.TagId);
        Assert.Equal("04FF", tag.PrimaryValue);
    }

    [Fact]
    public void Truncated_ndef_message_throws_format_exception()
    {
        var truncatedPayload = new byte[] { 0x51, 0x01, 0x05, (byte)'T' };
        var truncatedHeader = new byte[] { 0x51 };
        var truncatedShortLength = new byte[] { 0x51, 0x01 };
        var truncatedLongLength = new byte[] { 0xC1, 0x01, 0x00, 0x00 };
        var truncatedIdLength = new byte[] { 0xD9, 0x01, 0x00 };
        var truncatedId = new byte[] { 0xD9, 0x01, 0x00, 0x04, (byte)'T', 0xAA };
        var overrunLang = BuildShortRecord(tnf: 0x01, type: (byte)'T', [0x05, (byte)'e', (byte)'n'], true, true);

        Assert.Throws<FormatException>(() => NdefParser.Parse(truncatedPayload));
        Assert.Throws<FormatException>(() => NdefParser.Parse(truncatedHeader));
        Assert.Throws<FormatException>(() => NdefParser.Parse(truncatedShortLength));
        Assert.Throws<FormatException>(() => NdefParser.Parse(truncatedLongLength));
        Assert.Throws<FormatException>(() => NdefParser.Parse(truncatedIdLength));
        Assert.Throws<FormatException>(() => NdefParser.Parse(truncatedId));
        Assert.Throws<FormatException>(() => NdefParser.Parse(overrunLang));
    }

    // ---- Payload model -----------------------------------------------------

    [Fact]
    public void Primary_value_prefers_text_then_uri_then_id()
    {
        Assert.Equal("hello", NfcTagPayload.FromText("hello", tagId: "AA").PrimaryValue);
        Assert.Equal("https://x", NfcTagPayload.FromUri("https://x", tagId: "AA").PrimaryValue);
        Assert.Equal("AA", NfcTagPayload.FromId("AA").PrimaryValue);
        Assert.Null(new NfcTagPayload("   ", []).PrimaryValue);
    }

    [Fact]
    public void Payload_factories_validate_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => NfcTagPayload.FromText(null!));
        Assert.Throws<ArgumentException>(() => NfcTagPayload.FromUri("  "));
        Assert.Throws<ArgumentException>(() => NfcTagPayload.FromId(""));
        Assert.Throws<ArgumentNullException>(() => new NfcTagPayload(null, null!));
    }

    private static byte[] BuildShortRecord(
        byte tnf,
        byte type,
        ReadOnlySpan<byte> payload,
        bool messageBegin,
        bool messageEnd)
    {
        byte header = (byte)(0x10 | tnf);
        if (messageBegin)
        {
            header |= 0x80;
        }

        if (messageEnd)
        {
            header |= 0x40;
        }

        var buffer = new byte[3 + 1 + payload.Length];
        buffer[0] = header;
        buffer[1] = 1;
        buffer[2] = (byte)payload.Length;
        buffer[3] = type;
        payload.CopyTo(buffer.AsSpan(4));
        return buffer;
    }
}
