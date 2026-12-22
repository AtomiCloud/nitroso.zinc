using System.Security.Cryptography;
using System.Text;

namespace Domain.Withdrawal;

// RFC 4122 name-based UUID (version 5, SHA-1). Used for a deterministic clientRequestId: the same
// name always gives the same id, so a re-run of a tool replays the earlier create instead of
// making a second one.
public static class Uuid5
{
  public static Guid Create(Guid ns, string name)
  {
    var nsBytes = ns.ToByteArray();
    // the RFC hashes the namespace in network (big-endian) byte order; .NET stores the first three fields little-endian
    SwapGuidByteOrder(nsBytes);
    var data = Encoding.UTF8.GetBytes(name);
    var input = new byte[nsBytes.Length + data.Length];
    nsBytes.CopyTo(input, 0);
    data.CopyTo(input, nsBytes.Length);
    var hash = SHA1.HashData(input);
    var bytes = new byte[16];
    Array.Copy(hash, 0, bytes, 0, 16);
    bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
    bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
    SwapGuidByteOrder(bytes);
    return new Guid(bytes);
  }

  private static void SwapGuidByteOrder(byte[] b)
  {
    (b[0], b[3]) = (b[3], b[0]);
    (b[1], b[2]) = (b[2], b[1]);
    (b[4], b[5]) = (b[5], b[4]);
    (b[6], b[7]) = (b[7], b[6]);
  }
}
