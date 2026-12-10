namespace SaaS.Domain.Models
{
    public class EnviarCodigoModel
    {
        public string Email { get; set; } = string.Empty;
        public string? Telefone { get; set; }
        public string? Canal { get; set; }
    }
}

