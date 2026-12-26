namespace Agnosia.Android.Packages;

internal sealed record WorkApkTarget(long Version, string Name, long LastUpdateTime,
    bool Installed, bool IsSystem, bool Hidden, bool AwaitingHide);

internal static class WorkApkInstall
{
    public const string SystemAppError = "Для обновления системных приложений используйте системные настройки Android.";

    public static string UpdateMessage(string package, bool wasHidden, bool hidden, bool awaitingHide)
    {
        // PackageInstaller replaces code in place. A later manual choice always wins.
        var message = $"{package} обновлён в рабочем профиле.";
        if (wasHidden == (hidden || awaitingHide)) return message;
        return $"{message} Сейчас изоляция {(wasHidden ? "выключена" : "включена")}. Проверьте её в карточке приложения.";
    }

    public static string? CheckTarget(WorkApkTarget? target, bool personalCopy, long version)
    {
        if (target is { IsSystem: true }) return SystemAppError;
        if (target is not { Installed: true })
        {
            if (personalCopy) return "Приложение уже есть в личном профиле. Используйте «Копировать в рабочий».";
            return target is null ? null : "Пакет уже есть на устройстве, но недоступен в рабочем профиле.";
        }
        if (target.AwaitingHide) return "Сначала закройте и заморозьте рабочее приложение, затем выберите APK ещё раз.";
        if (version < target.Version) return $"Версия APK ({version}) ниже установленной ({target.Version}). Выберите более новую версию.";
        return null;
    }

    public static string Confirmation(string package, long version, string? name, WorkApkTarget? target, bool personalCopy)
    {
        var message = $"Рабочий профиль\n\nПакет\n{package}\n\nВерсия\n";
        var next = FormatVersion(version, name);
        if (target is null) return message + next;
        var shared = personalCopy
            ? "Android обновит приложение и в личном профиле. Данные профилей останутся раздельными."
            : "Если приложение есть в других профилях, там тоже изменится его версия.";
        return $"{message}{FormatVersion(target.Version, target.Name)} → {next}\n\n{shared}";
    }

    private static string FormatVersion(long code, string? name)
    {
        var display = VersionName(name);
        return string.IsNullOrWhiteSpace(display) ? code.ToString() : $"{display} ({code})";
    }

    // Keep APK-controlled text on one line. The version code is always displayed separately.
    public static string VersionName(string? name) => new((name ?? string.Empty)
        .Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) is not
            (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator)).Take(64).ToArray());

    public static void Copy(Stream input, Stream output, long maxBytes, CancellationToken cancellationToken)
    {
        // Reserve space for PackageInstaller's copy, including when the provider does not report a length.
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = input.Read(buffer);
            if (count == 0) break;
            total += count;
            if (total > maxBytes) throw new IOException("Not enough free space to stage this APK.");
            output.Write(buffer, 0, count);
        }
        if (total == 0) throw new InvalidDataException("Empty APK.");
    }
}
