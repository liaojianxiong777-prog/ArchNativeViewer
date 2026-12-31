using ACadSharp.IO.DWG.DwgStreamReaders;
using CSUtilities.Converters;
using System.IO;
using System.Text;

namespace ACadSharp.IO.DWG
{
	internal class DwgStreamReaderAC21 : DwgStreamReaderAC18
	{
		public DwgStreamReaderAC21(Stream stream, bool resetPosition) : base(stream, resetPosition) { }
		
		public override string ReadTextUnicode()
		{
			int textLength = (ushort)this.ReadShort<LittleEndianConverter>();
			string value;
			if (textLength == 0)
			{
				value = string.Empty;
			}
			else
			{
				// Use int so lengths >= 16384 chars (32768+ UTF-16 bytes) do not overflow signed short
				int length = textLength << 1;
				value = this.ReadString(length, Encoding.Unicode).Replace("\0", "");
			}
			return value;
		}
	
		public override string ReadVariableText()
		{
			int textLength = (ushort)this.ReadBitShort();
			string value;
			if (textLength == 0)
			{
				value = string.Empty;
			}
			else
			{
				// Use int so lengths >= 16384 chars (32768+ UTF-16 bytes) do not overflow signed short
				int length = textLength << 1;
				value = this.ReadString(length, Encoding.Unicode).Replace("\0", "");
			}
			return value;
		}
	}
}
