using System.Text;

namespace NuGetResolver.Collector;

/// <summary>
/// Единая пара <c>username</c>/<c>password</c> для всех настроенных feeds, требующих аутентификации (ТЗ §4.4).
/// </summary>
/// <remarks>
/// <para>Запись (<see langword="record"/>): равенство и хеш — по имени и паролю. <see cref="ToString"/> не
/// раскрывает ни пароль, ни имя — они не должны попадать в логи, отчёты и сообщения об ошибках.</para>
/// <para>Значение заголовка <c>Authorization</c> строит <see cref="RequestAuthenticator"/>, и только для доверенного
/// https-origin. Контекст доступа (<c>AccessContext</c>) из пары не выводится: его задаёт вызывающий код явно.</para>
/// </remarks>
public sealed record Credentials
{
    /// <summary>Схема аутентификации заголовка.</summary>
    public const string Scheme = "Basic";

    /// <summary>Создаёт пару учётных данных.</summary>
    /// <param name="username">Имя пользователя — непустая строка без «:» (RFC 7617).</param>
    /// <param name="password">Пароль или токен в его роли; пустая строка допустима.</param>
    /// <exception cref="ArgumentException">Пустое имя пользователя или «:» в нём.</exception>
    public Credentials(string username, string password)
    {
        if (string.IsNullOrEmpty(username))
        {
            throw new ArgumentException("Имя пользователя должно быть непустой строкой.", nameof(username));
        }

        if (username.Contains(':'))
        {
            throw new ArgumentException("Имя пользователя не должно содержать «:».", nameof(username));
        }

        ArgumentNullException.ThrowIfNull(password);
        Username = username;
        Password = password;
    }

    /// <summary>Имя пользователя.</summary>
    public string Username { get; }

    /// <summary>Пароль или токен.</summary>
    public string Password { get; }

    /// <summary>Значение заголовка <c>Authorization</c> для базовой аутентификации.</summary>
    internal string ToAuthorizationValue() =>
        Scheme + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Username + ":" + Password));

    /// <summary>Запись без имени и пароля.</summary>
    public override string ToString() => "Credentials { Username = ***, Password = *** }";
}
