using System.Text.RegularExpressions;

namespace SaaS.Domain.Models;

public static class DocumentoFiscal
{
    public static string? Normalizar(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor)) return null;
        var texto = valor.Trim().ToUpperInvariant();
        if (!Regex.IsMatch(texto, @"\A[A-Z0-9. /-]+\z"))
            throw new ArgumentException("Informe um CPF ou CNPJ válido.");
        var doc = Regex.Replace(texto, @"[. /-]", "");
        if (Regex.IsMatch(doc, @"\A[0-9]{11}\z") && !doc.All(c => c == doc[0]))
        {
            int DigitoCpf(int n)
            {
                var resto = Enumerable.Range(0,n).Sum(i => (doc[i]-'0')*(n+1-i)) % 11;
                return resto < 2 ? 0 : 11-resto;
            }
            if (doc[9]-'0' == DigitoCpf(9) && doc[10]-'0' == DigitoCpf(10)) return doc;
        }
        if (Regex.IsMatch(doc, @"\A[A-Z0-9]{12}[0-9]{2}\z") && !doc.Take(12).All(c => c == doc[0]))
        {
            int Digito(int[] pesos)
            {
                var resto = pesos.Select((peso,i)=>(doc[i]-48)*peso).Sum()%11;
                return resto < 2 ? 0 : 11-resto;
            }
            if (doc[12]-'0' == Digito([5,4,3,2,9,8,7,6,5,4,3,2]) &&
                doc[13]-'0' == Digito([6,5,4,3,2,9,8,7,6,5,4,3,2])) return doc;
        }
        throw new ArgumentException("Informe um CPF ou CNPJ válido, com dígitos verificadores corretos.");
    }
}
