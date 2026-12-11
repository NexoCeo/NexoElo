using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SaaS.Domain.Models
{
    [Table("EMPRESAS")]
    public class EmpresaModel : UsuarioModel
    {
        [Column("NOME_FANTASIA")]
        public string? NomeFantasia { get; set; }

        [Column("RAZAO_SOCIAL")]
        [System.Text.Json.Serialization.JsonIgnore]
        public string? RazaoSocial { get; set; }

        [NotMapped]
        [System.Text.Json.Serialization.JsonIgnore]
        public string? Cnpj { get => CpfCnpj; set => CpfCnpj = value; }

        [Column("USUARIO_FK")]
        public int UsuarioId { get; set; }
    }
}

