namespace SaaS.Domain.Exceptions;

public sealed class CheckoutConfiguracaoException(string codigo, string mensagem) : InvalidOperationException(mensagem)
{
    public string Codigo { get; } = codigo;
}

public sealed class CheckoutConflitoException(string codigo, string mensagem) : InvalidOperationException(mensagem)
{
    public string Codigo { get; } = codigo;
}
