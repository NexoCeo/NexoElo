using Microsoft.AspNetCore.Http;

namespace SaaS.Domain.Models
{
    public class UpdatePerfilModel
    {
        public string Nome { get; set; } = string.Empty;
        public string? NomeFantasia { get; set; }
        public string? RazaoSocial { get; set; }
        public string Email { get; set; } = string.Empty;
        public string? Telefone { get; set; }
        // Opcional: quando ausente, mantém o documento cadastrado.
        public string? CpfCnpj { get; set; }
        public string? Cnpj { get; set; }
        public IFormFile? FotoPerfil { get; set; }
        public IFormFile? FotoOriginal { get; set; }
    }
}
