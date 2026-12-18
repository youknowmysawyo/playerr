
using System;
using System.Text;

namespace playerr.Library
{
    /// <summary>
    /// Приводит имена исполнителей к единому виду
    /// для поиска совпадений.
    ///
    /// Не удаляет значимые слова и знаки пунктуации.
    /// Не пытается самостоятельно определять,
    /// являются ли два похожих имени одним исполнителем.
    /// </summary>
    internal static class ArtistNameNormalizer
    {
        public static string Normalize(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;

            // Приводим Unicode к совместимой нормальной форме.
            string source = name
                .Normalize(NormalizationForm.FormKC)
                .Trim();

            var result = new StringBuilder(source.Length);

            bool previousWasWhitespace = false;

            foreach (char character in source)
            {
                if (char.IsWhiteSpace(character))
                {
                    // Несколько пробелов подряд превращаем в один.
                    if (result.Length > 0 &&
                        !previousWasWhitespace)
                    {
                        result.Append(' ');
                    }

                    previousWasWhitespace = true;
                }
                else
                {
                    result.Append(character);
                    previousWasWhitespace = false;
                }
            }

            // Сравнение становится независимым от регистра.
            return result
                .ToString()
                .ToUpperInvariant();
        }
    }
}
