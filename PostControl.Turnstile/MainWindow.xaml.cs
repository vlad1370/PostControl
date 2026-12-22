using AForge.Video;
using AForge.Video.DirectShow;
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.Common;
using ZXing.Windows.Compatibility;
using Microsoft.AspNetCore.SignalR.Client;

namespace PostControl.GuardClient
{
    public partial class MainWindow : Window
    {
        private VideoCaptureDevice _videoSource;
        private FilterInfoCollection _videoDevices;
        private BarcodeReader _barcodeReader;
        private bool _isProcessing = false; // Защита от повторной отправки одного и того же кода
        private HubConnection _hubConnection;

        public MainWindow()
        {
            InitializeComponent();
            InitializeScanner();
            _ = InitializeSignalRAsync();
        }

        private void InitializeScanner()
        {
            // Инициализируем ридер QR-кодов
            _barcodeReader = new BarcodeReader
            {
                Options = new DecodingOptions
                {
                    PossibleFormats = new[] { BarcodeFormat.QR_CODE },
                    TryHarder = true
                }
            };

            // Ищем доступные камеры
            _videoDevices = new FilterInfoCollection(FilterCategory.VideoInputDevice);
            if (_videoDevices.Count == 0)
            {
                ResultText.Text = "Камера не найдена!";
                StartButton.IsEnabled = false;
            }
        }

        private void StartButton_Click(object sender, RoutedEventArgs e)
        {
            if (_videoDevices.Count == 0) return;

            // Берем первую доступную камеру
            _videoSource = new VideoCaptureDevice(_videoDevices[0].MonikerString);
            _videoSource.NewFrame += VideoSource_NewFrame;
            _videoSource.Start();

            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            ResultText.Text = "Камера запущена. Наведите на QR-код.";
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            StopCamera();
        }

        private void StopCamera()
        {
            if (_videoSource != null && _videoSource.IsRunning)
            {
                _videoSource.SignalToStop();
                _videoSource.NewFrame -= VideoSource_NewFrame;
                _videoSource = null;
            }
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
        }

        private async Task InitializeSignalRAsync()
        {
            _hubConnection = new HubConnectionBuilder()
                .WithUrl("http://localhost:5097/guardhub")
                .WithAutomaticReconnect()
                .Build();

            try
            {
                await _hubConnection.StartAsync();
                Dispatcher.Invoke(() => ResultText.Text = "SignalR подключён");
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => ResultText.Text = $"SignalR ошибка: {ex.Message}");
            }
        }

        private void VideoSource_NewFrame(object sender, NewFrameEventArgs eventArgs)
        {
            try
            {
                // Клонируем кадр для обработки
                Bitmap frame = (Bitmap)eventArgs.Frame.Clone();

                // Отображаем кадр в UI (в отдельном потоке)
                Dispatcher.Invoke(() =>
                {
                    CameraPreview.Source = BitmapToBitmapImage(frame);
                });

                // Если уже обрабатываем запрос - пропускаем кадр
                if (_isProcessing)
                {
                    frame.Dispose();
                    return;
                }

                // Пытаемся распознать QR-код
                var result = _barcodeReader.Decode(frame);
                frame.Dispose();

                if (result != null)
                {
                    _isProcessing = true;
                    string cardId = result.Text;

                    // Обновляем UI и отправляем запрос в фоне
                    Dispatcher.Invoke(() => ResultText.Text = $"Распознан ID: {cardId}\nОтправка на сервер...");

                    // Отправляем запрос асинхронно, чтобы не блокировать видео
                    Task.Run(() => SendAccessRequest(cardId));
                }
            }
            catch (Exception ex)
            {
                // Игнорируем ошибки отдельных кадров
                System.Diagnostics.Debug.WriteLine($"Ошибка кадра: {ex.Message}");
            }
        }

        private BitmapImage BitmapToBitmapImage(Bitmap bitmap)
        {
            using (var memory = new MemoryStream())
            {
                bitmap.Save(memory, ImageFormat.Bmp);
                memory.Position = 0;
                var bitmapImage = new BitmapImage();
                bitmapImage.BeginInit();
                bitmapImage.StreamSource = memory;
                bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
                bitmapImage.EndInit();
                bitmapImage.Freeze(); // Важно для передачи между потоками
                return bitmapImage;
            }
        }

        private async Task SendAccessRequest(string cardId)
        {
            try
            {
                // === НАСТРОЙКИ ПОДКЛЮЧЕНИЯ ===
                string serverIp = "127.0.0.1"; // IP вашего TCP-сервера
                int serverPort = 8888;
                string certPath = @"C:\Users\Admin\source\repos\PostControl\PostControl.Server\server.pfx"; // Путь к сертификату
                string certPassword = "123456";

                using (var tcpClient = new TcpClient())
                {
                    await tcpClient.ConnectAsync(serverIp, serverPort);

                    // Настраиваем TLS (принимаем самоподписанный сертификат)
                    using (var sslStream = new SslStream(tcpClient.GetStream(), false, (sender, cert, chain, errors) => true))
                    {
                        // Для аутентификации клиента сертификат не нужен, но нужен для шифрования
                        await sslStream.AuthenticateAsClientAsync("localhost");

                        // Формируем запрос
                        var request = new { CardId = cardId, PpId = 1 };
                        string jsonRequest = JsonSerializer.Serialize(request);
                        byte[] requestBytes = Encoding.UTF8.GetBytes(jsonRequest);

                        await sslStream.WriteAsync(requestBytes, 0, requestBytes.Length);
                        await sslStream.FlushAsync();

                        // Читаем ответ
                        byte[] buffer = new byte[4096];
                        int bytesRead = await sslStream.ReadAsync(buffer, 0, buffer.Length);
                        string jsonResponse = Encoding.UTF8.GetString(buffer, 0, bytesRead);

                        // Парсим ответ (предполагаем, что сервер возвращает AccessResponse)
                        using (JsonDocument doc = JsonDocument.Parse(jsonResponse))
                        {
                            var root = doc.RootElement;

                            // Ищем ключи без учёта регистра
                            bool allowed = false;
                            string message = string.Empty;
                            string userName = "Неизвестный";

                            foreach (var prop in root.EnumerateObject())
                            {
                                if (prop.Name.Equals("allowed", StringComparison.OrdinalIgnoreCase))
                                    allowed = prop.Value.GetBoolean();
                                else if (prop.Name.Equals("message", StringComparison.OrdinalIgnoreCase))
                                    message = prop.Value.GetString();
                                else if (prop.Name.Equals("userName", StringComparison.OrdinalIgnoreCase))
                                    userName = prop.Value.GetString();
                            }

                            Dispatcher.Invoke(() =>
                            {
                                ResultText.Text = $"ID: {cardId}\nПользователь: {userName}\nРезультат: {(allowed ? "✅ РАЗРЕШЁН" : "❌ ЗАПРЕЩЁН")}\nПричина: {message}";
                                ResultText.Foreground = allowed ? System.Windows.Media.Brushes.Green : System.Windows.Media.Brushes.Red;
                            });

                            // Отправляем событие в веб-журнал через SignalR
                            if (_hubConnection != null && _hubConnection.State == HubConnectionState.Connected)
                            {
                                try
                                {
                                    await _hubConnection.InvokeAsync("ReceiveEvent", new
                                    {
                                        eventType = allowed ? "access_granted" : "access_denied",
                                        userName = userName,
                                        result = allowed ? "РАЗРЕШЁН" : "ЗАПРЕЩЁН",
                                        reason = message,
                                        timestamp = DateTime.Now
                                    });
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine($"SignalR отправка: {ex.Message}");
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => ResultText.Text = $"Ошибка подключения: {ex.Message}");
            }
            finally
            {
                // Ждем 3 секунды, прежде чем разрешить сканирование снова
                await Task.Delay(3000);
                _isProcessing = false;
                Dispatcher.Invoke(() => ResultText.Text = "Готов к следующему сканированию...");
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            StopCamera();
            base.OnClosed(e);
        }
    }
}