using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PostControl.Shared.Models;
using PostControl.Web.Data;
using PostControl.Web.Models;

const string connectionString =
    "Server=DESKTOP-5GLVNLS\\SQLEXPRESS;Database=PostControlWebDB;Trusted_Connection=True;TrustServerCertificate=True;";

const string certPassword = "123456";

// Регистрируем DbContext
var services = new ServiceCollection();
services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString));
var serviceProvider = services.BuildServiceProvider();

// ЗАГРУЖАЕМ СЕРТИФИКАТ
string certPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "server.pfx");
if (!File.Exists(certPath))
{
    Console.WriteLine($"[TCP] Сертификат не найден: {certPath}");
    return;
}
var certificate = new X509Certificate2(certPath, certPassword);
Console.WriteLine($"[TCP] Сертификат загружен: {certPath}");

var listener = new TcpListener(IPAddress.Any, 8888);
listener.Start();
Console.WriteLine("TCP-сервер с TLS запущен на порту 8888");

while (true)
{
    var client = await listener.AcceptTcpClientAsync();
    _ = HandleClientAsync(client, serviceProvider, certificate);
}

static async Task HandleClientAsync(TcpClient client, IServiceProvider services, X509Certificate2 certificate)
{
    try
    {
        using (client)
        {
            var sslStream = new SslStream(client.GetStream(), false);
            await sslStream.AuthenticateAsServerAsync(certificate);

            // Читаем данные
            var buffer = new byte[4096];
            int bytesRead = await sslStream.ReadAsync(buffer);
            var requestJson = Encoding.UTF8.GetString(buffer, 0, bytesRead);
            var request = JsonSerializer.Deserialize<AccessRequest>(requestJson);

            // Защита от пустого запроса
            if (request == null || string.IsNullOrEmpty(request.CardId))
            {
                Console.WriteLine("[TCP] Некорректный запрос: пустой CardId");
                return;
            }

            Console.WriteLine($"[TCP] Получен запрос: CardId={request.CardId}");

            //ПРОВЕРКА ЧЕРЕЗ БД
            AccessResponse response;

            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                var user = await db.Users
                    .FirstOrDefaultAsync(u => u.CardId == request.CardId);

                if (user == null)
                {
                    response = new AccessResponse
                    {
                        Allowed = false,
                        Message = "Карта не найдена",
                        UserName = "Неизвестный"
                    };

                    db.AccessLogs.Add(new AccessLog
                    {
                        CardId = request.CardId,
                        UserName = "Неизвестный",
                        PpId = request.PpId,
                        Timestamp = DateTime.Now,
                        Result = "denied",
                        Reason = "Карта не найдена"
                    });
                    await db.SaveChangesAsync();
                }
                else if (user.IsBlocked)
                {
                    response = new AccessResponse
                    {
                        Allowed = false,
                        Message = "Пользователь заблокирован",
                        UserName = user.FullName
                    };

                    db.AccessLogs.Add(new AccessLog
                    {
                        CardId = request.CardId,
                        UserName = user.FullName,
                        PpId = request.PpId,
                        Timestamp = DateTime.Now,
                        Result = "denied",
                        Reason = "Пользователь заблокирован"
                    });
                    await db.SaveChangesAsync();
                }
                else
                {
                    // Проверка времени доступа (с TryParse)
                    var now = DateTime.Now;
                    var timeWindows = user.TimeWindows.Split('-');

                    if (!TimeSpan.TryParse(timeWindows[0], out var start) ||
                        !TimeSpan.TryParse(timeWindows[1], out var end))
                    {
                        Console.WriteLine($"[TCP] Некорректное TimeWindows у {user.FullName}: {user.TimeWindows}");

                        response = new AccessResponse
                        {
                            Allowed = false,
                            Message = "Ошибка конфигурации времени доступа",
                            UserName = user.FullName
                        };

                        db.AccessLogs.Add(new AccessLog
                        {
                            CardId = request.CardId,
                            UserName = user.FullName,
                            PpId = request.PpId,
                            Timestamp = DateTime.Now,
                            Result = "denied",
                            Reason = "Некорректное время доступа в БД"
                        });
                        await db.SaveChangesAsync();
                    }
                    else if (now.TimeOfDay < start || now.TimeOfDay > end)
                    {
                        user.FailedAttempts++;
                        if (user.FailedAttempts >= 3)
                        {
                            user.IsBlocked = true;
                        }
                        await db.SaveChangesAsync();

                        db.AccessLogs.Add(new AccessLog
                        {
                            CardId = request.CardId,
                            UserName = user.FullName,
                            PpId = request.PpId,
                            Timestamp = DateTime.Now,
                            Result = "denied",
                            Reason = user.IsBlocked
                                ? "Блокировка за 3 неудачные попытки"
                                : $"Время доступа истекло"
                        });
                        await db.SaveChangesAsync();

                        response = new AccessResponse
                        {
                            Allowed = false,
                            Message = user.IsBlocked
                                ? "Пользователь заблокирован за 3 нарушения"
                                : "Время доступа истекло",
                            UserName = user.FullName
                        };
                    }
                    else
                    {
                        user.FailedAttempts = 0;

                        db.AccessLogs.Add(new AccessLog
                        {
                            CardId = request.CardId,
                            UserName = user.FullName,
                            PpId = request.PpId,
                            Timestamp = DateTime.Now,
                            Result = "allowed",
                            Reason = "Доступ разрешён"
                        });
                        await db.SaveChangesAsync();

                        response = new AccessResponse
                        {
                            Allowed = true,
                            Message = "Проход разрешён (TLS)",
                            UserName = user.FullName
                        };
                    }
                }
            }

            var responseJson = JsonSerializer.Serialize(response);
            var responseBytes = Encoding.UTF8.GetBytes(responseJson);
            await sslStream.WriteAsync(responseBytes);
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[TCP] Ошибка: {ex.Message}");
    }
}