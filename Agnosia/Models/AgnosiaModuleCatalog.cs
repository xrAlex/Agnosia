namespace Agnosia.Models;

public static class AgnosiaModuleCatalog
{
    public static AgnosiaModuleMetadata FileShuttle { get; } = new(
        AgnosiaModuleKind.FileShuttle,
        "File Shuttle",
        "Передача файлов между личным и рабочим профилем",
        "Копируйте файлы между профилями через системное приложение «Файлы». " +
        "Кнопка ниже откроет его в личном профиле. Чтобы установить APK в рабочий профиль, откройте файл через «Файлы» со значком портфеля.");

    public static AgnosiaModuleMetadata VpnGuard { get; } = new(
        AgnosiaModuleKind.VpnGuard,
        "VPN Guard",
        "Отключение личного VPN перед запуском изолированного приложения",
        "VPN Guard отключает активный VPN при запуске изолированного приложения из Agnosia или по ярлыку. После заморозки можно автоматически включить выбранный VPN-клиент.");

    public static AgnosiaModuleMetadata Lockdown { get; } = new(
        AgnosiaModuleKind.Lockdown,
        "Lockdown",
        "Блокировка интернета выбранным приложениям рабочего профиля",
        "Lockdown позволяет заблокировать доступ к интернету приложениям в рабочем профиле, используя always ON VPN (у вас будет гореть значок VPN пока активен модуль), не влияет на основной профиль");

    public static AgnosiaModuleMetadata RiskEngine { get; } = new(
        AgnosiaModuleKind.RiskEngine,
        "Risk Engine",
        "Проверка доступа к личным данным и возможностей приложений",
        "В отчёте видно, какие разрешения приложение запросило и какие получило. Agnosia автоматически проверяет код новых и обновлённых приложений на устройстве. Так можно узнать, умеет ли приложение искать VPN или загружать дополнительные модули. Системные приложения пропускаются.");

    public static AgnosiaModuleMetadata Get(AgnosiaModuleKind kind)
    {
        return kind switch
        {
            AgnosiaModuleKind.FileShuttle => FileShuttle,
            AgnosiaModuleKind.Lockdown => Lockdown,
            AgnosiaModuleKind.VpnGuard => VpnGuard,
            AgnosiaModuleKind.RiskEngine => RiskEngine,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown Agnosia module kind.")
        };
    }
}
