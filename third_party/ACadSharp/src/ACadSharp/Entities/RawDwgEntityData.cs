using ACadSharp.IO.DWG;
using ACadSharp.IO.DWG.DwgStreamReaders;
using CSMath;
using System;
using System.IO;
using System.Text;

namespace ACadSharp.Entities
{
	/// <summary>
	/// Preserved raw DWG bit streams for an unlisted/custom entity or non-graphical object
	/// (such as Tangent TArch / T20 TCH_* objects), captured immediately after common DWG entity/object headers.
	/// </summary>
	public sealed class RawDwgEntityData
	{
		public ACadVersion Version { get; init; }

		public Encoding Encoding { get; init; }

		public ulong EntityHandle { get; init; }

		/// <summary>
		/// Slice of the AcDb:AcDbObjects stream covering this object's custom payload.
		/// All bit positions below are relative to the start of <see cref="Buffer"/>.
		/// </summary>
		public byte[] Buffer { get; init; }

		public long ObjectStartBit { get; init; }
		public long ObjectEndBit { get; init; }

		public bool HasSeparateTextStream { get; init; }
		public bool TextIsEmpty { get; init; }
		public long TextStartBit { get; init; }
		public long TextEndBit { get; init; }

		public long HandleStartBit { get; init; }
		public long HandleEndBit { get; init; }

		/// <summary>
		/// Raw AcDbProxyGraphic byte stream if present on this entity.
		/// </summary>
		public byte[] ProxyGraphics { get; init; }

		public long ObjectBitLength => Math.Max(0, this.ObjectEndBit - this.ObjectStartBit);
		public long TextBitLength => this.TextIsEmpty ? 0 : Math.Max(0, this.TextEndBit - this.TextStartBit);
		public long HandleBitLength => Math.Max(0, this.HandleEndBit - this.HandleStartBit);

		public DwgCustomStreamReader CreateReader()
		{
			return new DwgCustomStreamReader(this);
		}
	}

	/// <summary>
	/// Public bit-level DWG filer reader wrapping ACadSharp's version-aware DWG stream readers
	/// (main object data stream, separated string stream, and handle reference stream).
	/// </summary>
	public sealed class DwgCustomStreamReader
	{
		private readonly RawDwgEntityData _raw;
		private readonly IDwgStreamReader _objectReader;
		private readonly IDwgStreamReader _textReader;
		private readonly IDwgStreamReader _handleReader;
		private readonly IDwgStreamReader _merged;

		internal DwgCustomStreamReader(RawDwgEntityData raw)
		{
			this._raw = raw ?? throw new ArgumentNullException(nameof(raw));
			var enc = raw.Encoding ?? Encoding.Default;

			var objMs = new MemoryStream(raw.Buffer, writable: false);
			this._objectReader = DwgStreamReaderBase.GetStreamHandler(raw.Version, objMs, enc);
			this._objectReader.SetPositionInBits(raw.ObjectStartBit);

			var hndMs = new MemoryStream(raw.Buffer, writable: false);
			this._handleReader = DwgStreamReaderBase.GetStreamHandler(raw.Version, hndMs, enc);
			this._handleReader.SetPositionInBits(raw.HandleStartBit);

			if (raw.HasSeparateTextStream)
			{
				var txtMs = new MemoryStream(raw.Buffer, writable: false);
				this._textReader = DwgStreamReaderBase.GetStreamHandler(raw.Version, txtMs, enc);
				if (raw.TextIsEmpty)
				{
					this._textReader.Position = txtMs.Length;
				}
				else
				{
					this._textReader.SetPositionInBits(raw.TextStartBit);
				}
			}
			else
			{
				this._textReader = this._objectReader;
			}

			this._merged = new DwgMergedReader(this._objectReader, this._textReader, this._handleReader);
		}

		public RawDwgEntityData Raw => this._raw;
		public ACadVersion Version => this._raw.Version;
		public ulong EntityHandle => this._raw.EntityHandle;

		public long ObjectPositionInBits => this._objectReader.PositionInBits();
		public long ObjectBitsRemaining => Math.Max(0, this._raw.ObjectEndBit - this._objectReader.PositionInBits());

		public long TextPositionInBits => this._raw.TextIsEmpty ? this._raw.TextEndBit : this._textReader.PositionInBits();
		public long TextBitsRemaining => this._raw.TextIsEmpty ? 0 : Math.Max(0, this._raw.TextEndBit - this._textReader.PositionInBits());

		public long HandlePositionInBits => this._handleReader.PositionInBits();
		public long HandleBitsRemaining => Math.Max(0, this._raw.HandleEndBit - this._handleReader.PositionInBits());

		public void SetObjectPositionInBits(long bitPos) => this._objectReader.SetPositionInBits(bitPos);
		public void SetTextPositionInBits(long bitPos) => this._textReader.SetPositionInBits(bitPos);
		public void SetHandlePositionInBits(long bitPos) => this._handleReader.SetPositionInBits(bitPos);

		public bool ReadBit() => this._merged.ReadBit();
		public byte Read2Bits() => this._merged.Read2Bits();
		public byte ReadByte() => this._merged.ReadByte();
		public byte[] ReadBytes(int length) => this._merged.ReadBytes(length);

		public short ReadRawShort() => this._objectReader.ReadShort();
		public ushort ReadRawUShort() => (ushort)this._objectReader.ReadShort();
		public long ReadRawLong() => this._objectReader.ReadRawLong();
		public long ReadRawLongLong() => BitConverter.ToInt64(this._objectReader.ReadBytes(8), 0);
		public double ReadRawDouble() => this._objectReader.ReadDouble();

		public short ReadBitShort() => this._merged.ReadBitShort();
		public bool ReadBitShortAsBool() => this._merged.ReadBitShortAsBool();
		public int ReadBitLong() => this._merged.ReadBitLong();
		public long ReadBitLongLong() => this._merged.ReadBitLongLong();
		public double ReadBitDouble() => this._merged.ReadBitDouble();
		public double ReadBitDoubleWithDefault(double def) => this._merged.ReadBitDoubleWithDefault(def);

		public XY Read2RawDouble() => this._merged.Read2RawDouble();
		public XY Read2BitDouble() => this._merged.Read2BitDouble();
		public XY Read2BitDoubleWithDefault(XY def) => this._merged.Read2BitDoubleWithDefault(def);

		public XYZ Read3RawDouble() => this._merged.Read3RawDouble();
		public XYZ Read3BitDouble() => this._merged.Read3BitDouble();
		public XYZ Read3BitDoubleWithDefault(XYZ def) => this._merged.Read3BitDoubleWithDefault(def);
		public XYZ ReadBitExtrusion() => this._merged.ReadBitExtrusion();

		public string ReadVariableText()
		{
			if (this._raw.HasSeparateTextStream && (this._raw.TextIsEmpty || this.TextBitsRemaining <= 0))
				return string.Empty;
			return this._merged.ReadVariableText();
		}

		public ulong ReadHandleReference() => this._merged.HandleReference(this._raw.EntityHandle);
		public ulong ReadHandleReference(ulong referenceHandle) => this._merged.HandleReference(referenceHandle);
		public ulong ReadHandleReference(out DwgReferenceType referenceType) => this._merged.HandleReference(this._raw.EntityHandle, out referenceType);
		public ulong ReadHandleReference(ulong referenceHandle, out DwgReferenceType referenceType) => this._merged.HandleReference(referenceHandle, out referenceType);
	}
}
