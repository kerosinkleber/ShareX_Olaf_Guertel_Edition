#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using System;
using System.IO;
using System.Security;
using System.Text;

namespace ShareX.HelpersLib
{
    /// <summary>Adds the source URL to PNG and JPEG data as XMP metadata (dc:source), without encoding the image again.</summary>
    public static class ImageSourceURLWriter
    {
        private const int MaxJPEGSegmentLength = 65533;

        private static readonly byte[] pngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        /// <summary>Returns null if the format is not supported.</summary>
        public static byte[] AddURL(byte[] image, string url)
        {
            if (image == null || string.IsNullOrEmpty(url))
            {
                return null;
            }

            byte[] xmp = Encoding.UTF8.GetBytes(CreateXMP(url));

            if (image.Length > 33 && image.AsSpan(0, 8).SequenceEqual(pngSignature))
            {
                // Signature (8 bytes) and IHDR (25 bytes) must come first.
                return Insert(image, 33, CreatePNGChunk(xmp));
            }

            if (image.Length > 4 && image[0] == 0xFF && image[1] == 0xD8)
            {
                int position = 2;

                // The JFIF segment must stay directly after the start of the image.
                if (image[2] == 0xFF && image[3] == 0xE0 && image.Length > 6)
                {
                    position += 2 + ((image[4] << 8) | image[5]);
                }

                byte[] header = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
                int length = header.Length + xmp.Length;

                if (position > image.Length || length > MaxJPEGSegmentLength)
                {
                    return null;
                }

                using MemoryStream segment = new MemoryStream();
                segment.Write(new byte[] { 0xFF, 0xE1, (byte)((length + 2) >> 8), (byte)(length + 2) });
                segment.Write(header);
                segment.Write(xmp);
                return Insert(image, position, segment.ToArray());
            }

            return null;
        }

        private static string CreateXMP(string url)
        {
            return "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>" +
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">" +
                $"<dc:source>{SecurityElement.Escape(url)}</dc:source>" +
                "</rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end=\"r\"?>";
        }

        private static byte[] CreatePNGChunk(byte[] xmp)
        {
            using MemoryStream data = new MemoryStream();
            data.Write(Encoding.ASCII.GetBytes("iTXt"));
            // Keyword terminator, no compression (2 bytes), empty language and translated keyword.
            data.Write(Encoding.ASCII.GetBytes("XML:com.adobe.xmp\0\0\0\0\0"));
            data.Write(xmp);
            byte[] typeAndData = data.ToArray();

            using MemoryStream chunk = new MemoryStream();
            chunk.Write(GetBigEndianBytes((uint)(typeAndData.Length - 4)));
            chunk.Write(typeAndData);
            chunk.Write(GetBigEndianBytes(GetCRC32(typeAndData)));
            return chunk.ToArray();
        }

        private static uint GetCRC32(byte[] data)
        {
            uint crc = 0xFFFFFFFF;

            foreach (byte b in data)
            {
                crc ^= b;

                for (int i = 0; i < 8; i++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
                }
            }

            return ~crc;
        }

        private static byte[] GetBigEndianBytes(uint value)
        {
            return new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
        }

        private static byte[] Insert(byte[] source, int position, byte[] data)
        {
            byte[] result = new byte[source.Length + data.Length];
            source.AsSpan(0, position).CopyTo(result);
            data.CopyTo(result, position);
            source.AsSpan(position).CopyTo(result.AsSpan(position + data.Length));
            return result;
        }
    }
}
