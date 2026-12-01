using KeePassLib.Cryptography.PasswordGenerator;
using KeePassLib.Security;

namespace Onyx.Core;

/// <summary>Генератор паролей на базе генератора KeePassLib.</summary>
public static class PasswordGenerator
{
    public static string Generate(int length = 20, bool symbols = true)
    {
        if (length is < 4 or > 256) throw new ArgumentOutOfRangeException(nameof(length));
        var profile = new PwProfile
        {
            GeneratorType = PasswordGeneratorType.CharSet,
            Length = (uint)length,
            ExcludeLookAlike = true,
        };
        profile.CharSet = new PwCharSet();
        profile.CharSet.Add(PwCharSet.UpperCase);
        profile.CharSet.Add(PwCharSet.LowerCase);
        profile.CharSet.Add(PwCharSet.Digits);
        if (symbols) profile.CharSet.Add("!#$%&*+-=?@_");

        var err = PwGenerator.Generate(out ProtectedString ps, profile, null, null);
        if (err != PwgError.Success) throw new InvalidOperationException("Не удалось сгенерировать пароль: " + err);
        return ps.ReadString();
    }
}
