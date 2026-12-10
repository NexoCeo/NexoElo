namespace SaaS.Domain.Models
{
    public class EnderecoGeocodificadoModel
    {
        public List<string> Paises { get; init; } = [];
        public List<string> Estados { get; init; } = [];
        public List<string> Cidades { get; init; } = [];
        public string? Cep { get; init; }
        public string? Logradouro { get; init; }
        public string? Numero { get; init; }
        public string? Bairro { get; init; }
        public string? CodigoPais { get; init; }
    }
}
