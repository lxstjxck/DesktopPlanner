using System.IO;
using System.Net.Http;
using System.Text.Json;
using DesktopPlanner.Infrastructure;

namespace DesktopPlanner.App;

internal static class UpdateError
{
    internal static string Message(Exception error) => error switch
    {
        UpdateException => error.Message,
        OperationCanceledException => "Время ожидания истекло. Повторите попытку позже.",
        HttpRequestException => "Не удалось связаться с GitHub. Проверьте подключение к интернету и повторите попытку.",
        JsonException or InvalidOperationException or KeyNotFoundException or FormatException =>
            "Не удалось обработать сведения об обновлении. Повторите попытку позже.",
        IOException or UnauthorizedAccessException => "Не удалось загрузить или подготовить установщик. Повторите попытку.",
        _ => "Не удалось выполнить обновление. Повторите попытку."
    };
}
