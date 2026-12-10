namespace SaaS.Domain.Models
{
    public class ValidarCodigoModel
    {
        public string Email { get; set; } = string.Empty;
        public string? Telefone { get; set; }
        public string? Canal { get; set; }
        public string Codigo { get; set; } = string.Empty;
    }
}

