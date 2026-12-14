using Microsoft.Extensions.AI;

namespace Freehand.Core;

/// <summary>Настройки подключения к модели.</summary>
/// <param name="ApiKey">Ключ API провайдера.</param>
/// <param name="Model">Идентификатор модели.</param>
/// <param name="BaseUrl">Свой endpoint; <see langword="null"/> — стандартный адрес провайдера.</param>
public sealed record ChatProviderSettings(string ApiKey, string Model, Uri? BaseUrl = null)
{
    /// <summary>Без ключа: запись может попасть в журнал или сообщение об ошибке.</summary>
    public override string ToString() => $"модель {this.Model}, endpoint {this.BaseUrl?.ToString() ?? "по умолчанию"}";
}

/// <summary>Провайдер модели: по настройкам создаёт <see cref="IChatClient"/> с вызовом средств.</summary>
public interface IChatClientProvider
{
    /// <summary>Имя, по которому провайдера выбирают в настройках.</summary>
    string Name { get; }

    /// <summary>Создаёт клиента модели. В сеть не обращается.</summary>
    IChatClient CreateChatClient(ChatProviderSettings settings);
}
