using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PropertyAssessmentApp.Models;

[Table("IntegrationAccounts")]
public class IntegrationAccount
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required(ErrorMessage = "Company name is required.")]
    [MaxLength(150)]
    [Display(Name = "Company")]
    public string Company { get; set; } = string.Empty;

    [Required(ErrorMessage = "Username is required.")]
    [MaxLength(100)]
    [Display(Name = "Username")]
    public string Username { get; set; } = string.Empty;

    [Required]
    public string PasswordHash { get; set; } = string.Empty;

    [Display(Name = "Active")]
    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public DateTime? LastUsedAt { get; set; }
}
