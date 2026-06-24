
using Microsoft.EntityFrameworkCore;
using trainee_management.Models.Entities;

namespace trainee_management.Database;
public class AppDBContext(DbContextOptions<AppDBContext> options) : DbContext(options)
{
    public DbSet<Metadata> Metadata {get;set;}

    public DbSet<ProcessingJob> ProcessingJob {get;set;}

}