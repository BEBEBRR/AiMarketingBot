using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using dotenv.net;
using Newtonsoft.Json;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace AiMarketingBot
{
    class Program
    {
        // Ключи загружаются из .env файла
        private static string TelegramBotToken;
        private static string GeminiApiKey;

        private static TelegramBotClient _botClient;
        private static readonly HttpClient _httpClient = new HttpClient();

        private static Dictionary<long, string> _userStates = new Dictionary<long, string>();
        private static Dictionary<long, string> _userBrands = new Dictionary<long, string>();

        static async Task Main(string[] args)
        {
            // Загружаем переменные окружения из .env файла
            DotEnv.Load();
            TelegramBotToken = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");
            GeminiApiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");

            if (string.IsNullOrEmpty(TelegramBotToken) || string.IsNullOrEmpty(GeminiApiKey))
            {
                Console.WriteLine("❌ Ошибка: Не найдены переменные окружения. Проверь файл .env");
                return;
            }

            using var cts = new CancellationTokenSource();
            _botClient = new TelegramBotClient(TelegramBotToken, cancellationToken: cts.Token);

            _botClient.OnMessage += OnMessage;
            _botClient.OnUpdate += OnUpdate;
            _botClient.OnError += OnError;

            var me = await _botClient.GetMe();
            Console.WriteLine($"[СЕНЬОР-ЛОГ] Бот @{me.Username} запущен! Чтение скриншотов из 2ГИС активировано! 🚀");

            Console.ReadLine();
            cts.Cancel();
        }

        private static async Task OnMessage(Message message, UpdateType type)
        {
            var chatId = message.Chat.Id;

            // 1. Обработка команды /start
            if (message.Text == "/start")
            {
                _userStates.Remove(chatId);

                var inlineKeyboard = new InlineKeyboardMarkup(new[]
                {
                    new[] { InlineKeyboardButton.WithCallbackData("🏢 Настроить бренд", "action_set_brand") },
                    new[]
                    {
                        InlineKeyboardButton.WithCallbackData("✍️ Написать пост", "action_post"),
                        InlineKeyboardButton.WithCallbackData("🗓 Контент-план", "action_plan")
                    },
                    new[]
                    {
                        InlineKeyboardButton.WithCallbackData("🎯 Анализ ЦА", "action_audience"),
                        InlineKeyboardButton.WithCallbackData("🧲 Заголовки", "action_headline")
                    },
                    new[]
                    {
                        InlineKeyboardButton.WithCallbackData("👁 Анализ дизайна (Фото)", "action_vision"),
                        // Обновили название кнопки
                        InlineKeyboardButton.WithCallbackData("📊 Анализ отзывов (Файл/Скрин)", "action_file")
                    },
                    new[] { InlineKeyboardButton.WithCallbackData("🔄 Начать заново (Сброс)", "action_reset_request") }
                });

                string brandInfo = _userBrands.ContainsKey(chatId)
                    ? $"\n\n✅ Твой бренд: {_userBrands[chatId]}"
                    : "\n\n❌ Бренд не настроен.";

                await _botClient.SendMessage(chatId, $"Привет! Я твой AI Marketing-агент 🤖{brandInfo}\n\nВыбери действие или запиши мне голосовое сообщение!", replyMarkup: inlineKeyboard);
                return;
            }

            string userText = message.Text;

            // 🎤 2. ГОЛОСОВОЕ СООБЩЕНИЕ
            if (message.Type == MessageType.Voice)
            {
                var transcribeMsg = await _botClient.SendMessage(chatId, "🎤 Распознаю твой голос...");

                var file = await _botClient.GetFile(message.Voice.FileId);
                using var memoryStream = new MemoryStream();
                await _botClient.DownloadFile(file.FilePath, memoryStream);
                string base64Audio = Convert.ToBase64String(memoryStream.ToArray());

                string prompt = "Пожалуйста, расшифруй это аудио в текст. Напиши ТОЛЬКО то, что сказано в аудио, слово в слово, без твоих комментариев и без кавычек.";
                userText = await GetGeminiMediaResponse(prompt, base64Audio, "audio/ogg");

                if (userText.Contains("Произошла ошибка"))
                {
                    await _botClient.EditMessageText(chatId, transcribeMsg.Id, "❌ Ошибка при распознавании голоса.");
                    return;
                }

                await _botClient.EditMessageText(chatId, transcribeMsg.Id, $"🎤 Распознано: {userText}");
            }

            // Если нет текста и это не фото и не документ
            if (string.IsNullOrEmpty(userText) && message.Type != MessageType.Photo && message.Type != MessageType.Document) return;

            // 3. ОБРАБОТКА СОСТОЯНИЙ (Ожидание данных)
            if (_userStates.TryGetValue(chatId, out string state))
            {
                // 📊 ОБРАБОТКА ФАЙЛА ИЛИ СКРИНШОТА С ОТЗЫВАМИ
                if (state == "action_file")
                {
                    // Теперь мы принимаем и Документы, и Фотографии
                    if (message.Type != MessageType.Document && message.Type != MessageType.Photo)
                    {
                        await _botClient.SendMessage(chatId, "❌ Пожалуйста, отправь мне ФАЙЛ (.txt/.csv) или СКРИНШОТ (фото) с отзывами!");
                        return;
                    }

                    var thinkingFileMsg = await _botClient.SendMessage(chatId, "⏳ Читаю и анализирую отзывы...");
                    string aiResponse = "";

                    // ЕСЛИ СКИНУЛИ ТЕКСТОВЫЙ ФАЙЛ
                    if (message.Type == MessageType.Document)
                    {
                        var fileId = message.Document.FileId;
                        var fileInfo = await _botClient.GetFile(fileId);
                        using var memoryStream = new MemoryStream();
                        await _botClient.DownloadFile(fileInfo.FilePath, memoryStream);

                        string fileContent = Encoding.UTF8.GetString(memoryStream.ToArray());
                        if (fileContent.Length > 30000) fileContent = fileContent.Substring(0, 30000);

                        string prompt = $"Ты аналитик. Я скидываю тебе выгрузку данных/отзывов клиентов. Сделай четкую выжимку:\n1) Главные плюсы (за что хвалят)\n2) Главные минусы (на что жалуются)\n3) Дай 3 конкретные идеи, как улучшить продукт.\n\nДанные из файла:\n{fileContent}";
                        aiResponse = await GetGeminiResponse(prompt);
                    }
                    // ЕСЛИ СКИНУЛИ ФОТОГРАФИЮ (СКРИНШОТ ИЗ 2ГИС)
                    else if (message.Type == MessageType.Photo)
                    {
                        var photoSize = message.Photo.Last();
                        var fileInfo = await _botClient.GetFile(photoSize.FileId);
                        using var memoryStream = new MemoryStream();
                        await _botClient.DownloadFile(fileInfo.FilePath, memoryStream);
                        string base64Image = Convert.ToBase64String(memoryStream.ToArray());

                        // Промпт специально для чтения текста с картинки
                        string prompt = "Ты профессиональный аналитик. Пользователь прислал тебе скриншот отзывов (например, из 2ГИС или Яндекса). Внимательно прочитай текст отзывов на картинке и сделай выжимку:\n1) Главные плюсы (за что хвалят)\n2) Главные минусы (на что жалуются)\n3) Дай 3 конкретные бизнес-идеи, как исправить минусы или улучшить сервис.";
                        aiResponse = await GetGeminiMediaResponse(prompt, base64Image, "image/jpeg");
                    }

                    aiResponse = aiResponse.Replace("**", "").Replace("*", "•");
                    await _botClient.EditMessageText(chatId, thinkingFileMsg.Id, aiResponse);
                    _userStates.Remove(chatId);
                    return;
                }

                // 👁 ОБРАБОТКА КАРТИНКИ (Дизайн)
                if (state == "action_vision")
                {
                    if (message.Type != MessageType.Photo)
                    {
                        await _botClient.SendMessage(chatId, "❌ Пожалуйста, отправь мне КАРТИНКУ (фотографию)!");
                        return;
                    }

                    var thinkingMessage = await _botClient.SendMessage(chatId, "⏳ Рассматриваю дизайн...");

                    var photoSize = message.Photo.Last();
                    var file = await _botClient.GetFile(photoSize.FileId);

                    using var memoryStream = new MemoryStream();
                    await _botClient.DownloadFile(file.FilePath, memoryStream);
                    string base64Image = Convert.ToBase64String(memoryStream.ToArray());

                    string prompt = "Ты профессиональный арт-директор. Проанализируй этот рекламный креатив. Напиши 3 плюса и 3 минуса дизайна, дай совет, как сделать картинку более продающей.";

                    string aiResponse = await GetGeminiMediaResponse(prompt, base64Image, "image/jpeg");
                    aiResponse = aiResponse.Replace("**", "").Replace("*", "•");

                    await _botClient.EditMessageText(chatId, thinkingMessage.Id, aiResponse);
                    _userStates.Remove(chatId);
                    return;
                }

                // ОБРАБОТКА ТЕКСТА
                if (string.IsNullOrEmpty(userText)) return;

                if (state == "action_set_brand")
                {
                    _userBrands[chatId] = userText;
                    _userStates.Remove(chatId);
                    await _botClient.SendMessage(chatId, "✅ Отлично! Бренд сохранен! Жми /start");
                    return;
                }

                var textThinkingMsg = await _botClient.SendMessage(chatId, "⏳ Пишу магию...");
                string brandContext = _userBrands.ContainsKey(chatId) ? $"Контекст бизнеса: '{_userBrands[chatId]}'. " : "";
                string fullPrompt = "";

                if (state == "action_post") fullPrompt = $"{brandContext} Напиши пост: '{userText}'. AIDA, эмодзи, хэштеги.";
                else if (state == "action_plan") fullPrompt = $"{brandContext} Составь контент-план на 7 дней для: '{userText}'.";
                else if (state == "action_audience") fullPrompt = $"{brandContext} Анализ ЦА для: '{userText}'. 1) Боли 2) Страхи 3) Желания 4) Возражения.";
                else if (state == "action_headline") fullPrompt = $"{brandContext} 5 кликбейтных заголовков для: '{userText}'.";

                string textResponse = await GetGeminiResponse(fullPrompt);
                textResponse = textResponse.Replace("**", "").Replace("*", "•");

                await _botClient.EditMessageText(chatId, textThinkingMsg.Id, textResponse);
                _userStates.Remove(chatId);
            }
            else
            {
                if (message.Type == MessageType.Voice)
                {
                    var thinkingMsg = await _botClient.SendMessage(chatId, "⏳ Обдумываю задачу...");

                    string brandContext = _userBrands.ContainsKey(chatId) ? $"Контекст бизнеса клиента: '{_userBrands[chatId]}'. " : "";
                    string prompt = $"{brandContext} Ты крутой маркетолог. Пользователь просит: '{userText}'. Выполни это. Отвечай только по маркетингу/бизнесу.";

                    string aiResponse = await GetGeminiResponse(prompt);
                    aiResponse = aiResponse.Replace("**", "").Replace("*", "•");

                    await _botClient.EditMessageText(chatId, thinkingMsg.Id, aiResponse);
                }
                else
                {
                    await _botClient.SendMessage(chatId, "Сначала выбери действие в меню /start или запиши мне голосовое ⬇️");
                }
            }
        }

        private static async Task OnUpdate(Update update)
        {
            if (update is { CallbackQuery: { } query })
            {
                var chatId = query.Message!.Chat.Id;
                var action = query.Data;

                // ⚠️ ЗАПРОС НА ПОДТВЕРЖДЕНИЕ СБРОСА
                if (action == "action_reset_request")
                {
                    var confirmKeyboard = new InlineKeyboardMarkup(new[]
                    {
                        new[]
                        {
                            InlineKeyboardButton.WithCallbackData("✅ Да, забыть всё", "action_reset_confirm"),
                            InlineKeyboardButton.WithCallbackData("❌ Отмена", "action_reset_cancel")
                        }
                    });

                    await _botClient.AnswerCallbackQuery(query.Id);
                    await _botClient.SendMessage(chatId, "⚠️ Ты уверен, что хочешь сбросить настройки? Я забуду всю информацию о твоем бренде.", replyMarkup: confirmKeyboard);
                    return;
                }

                // ✅ ЕСЛИ ПОЛЬЗОВАТЕЛЬ ПОДТВЕРДИЛ СБРОС
                if (action == "action_reset_confirm")
                {
                    _userBrands.Remove(chatId);
                    _userStates.Remove(chatId);

                    await _botClient.AnswerCallbackQuery(query.Id, "Память очищена!");
                    await _botClient.SendMessage(chatId, "🧹 Память полностью очищена! Я готов к новым проектам.\nЖми /start чтобы начать заново.");
                    return;
                }

                // ❌ ЕСЛИ ПОЛЬЗОВАТЕЛЬ ОТМЕНИЛ СБРОС
                if (action == "action_reset_cancel")
                {
                    await _botClient.AnswerCallbackQuery(query.Id, "Отменено");
                    await _botClient.SendMessage(chatId, "Отличный выбор! Продолжаем работу с текущим брендом. Жми /start для возврата в меню.");
                    return;
                }

                _userStates[chatId] = action;
                await _botClient.AnswerCallbackQuery(query.Id);

                string replyText = action switch
                {
                    "action_set_brand" => "Опиши свой бизнес, продукт и стиль общения.",
                    "action_post" => "Отлично! Напиши мне тему поста.",
                    "action_plan" => "Опиши продукт, а я составлю план на неделю 🗓",
                    "action_audience" => "Что продаешь? Опиши, и я выдам портрет ЦА 🎯",
                    "action_headline" => "Отправь скучный заголовок, и я сделаю 5 пушек! 🧲",
                    "action_vision" => "🖼 Отправь картинку (рекламный баннер/логотип), и я разберу её!",
                    "action_file" => "📄 Отправь мне ФАЙЛ (.txt/.csv) или СКРИНШОТ с отзывами из 2ГИС, и я сделаю подробную аналитику!",
                    _ => "Неизвестная команда"
                };

                await _botClient.SendMessage(chatId, replyText);
            }
        }

        private static Task OnError(Exception exception, HandleErrorSource source)
        {
            Console.WriteLine($"[ОШИБКА TELEGRAM] {exception.Message}");
            return Task.CompletedTask;
        }

        private static async Task<string> GetGeminiResponse(string prompt)
        {
            prompt += " Не используй форматирование Markdown (звездочки).";
            // ВАЖНО: Модель gemini-1.5-flash (flash-latest вызывает ошибку)
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-flash-latest:generateContent?key={GeminiApiKey}";
            var requestBody = new { contents = new[] { new { parts = new[] { new { text = prompt } } } } };
            return await SendGeminiRequest(url, requestBody);
        }

        private static async Task<string> GetGeminiMediaResponse(string prompt, string base64Data, string mimeType)
        {
            prompt += " Не используй форматирование Markdown (звездочки).";
            // ВАЖНО: Модель gemini-1.5-flash (flash-latest вызывает ошибку)
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-flash-latest:generateContent?key={GeminiApiKey}";

            var requestBody = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new object[]
                        {
                            new { text = prompt },
                            new { inlineData = new { mimeType = mimeType, data = base64Data } }
                        }
                    }
                }
            };
            return await SendGeminiRequest(url, requestBody);
        }

        private static async Task<string> SendGeminiRequest(string url, object requestBody)
        {
            string jsonBody = JsonConvert.SerializeObject(requestBody);
            var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

            try
            {
                HttpResponseMessage response = await _httpClient.PostAsync(url, content);
                string responseString = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"\n[ОШИБКА ОТ GOOGLE API]: Код {response.StatusCode}");
                    Console.WriteLine(responseString);
                    Console.ResetColor();
                    return $"Произошла ошибка API. Проверь консоль разработчика.";
                }

                dynamic jsonResponse = JsonConvert.DeserializeObject(responseString);
                return jsonResponse.candidates[0].content.parts[0].text;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"\n[ОШИБКА В КОДЕ C#]: {ex.Message}");
                Console.ResetColor();
                return "Ошибка на сервере. Попробуй позже.";
            }
        }
    }
}