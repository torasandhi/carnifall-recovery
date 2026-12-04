using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;
using CarnifallRecoveryBackend.Services;

namespace CarnifallRecoveryBackend;

public static class Program
{
    public static void Main(string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        // Local by default. An explicit ASPNETCORE_URLS can point multiple test PCs here.
        if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
            builder.WebHost.UseUrls("http://127.0.0.1:3000");
        builder.Services.AddControllers();
        builder.Services.AddSingleton<FirestoreDb>(CreateFirestoreDatabase);
        builder.Services.AddHostedService<ExpiredMatchCleanup>();

        WebApplication application = builder.Build();
        application.MapControllers();
        application.Run();
    }

    private static FirestoreDb CreateFirestoreDatabase(IServiceProvider serviceProvider)
    {
        // Use the existing private credential location when no environment override is supplied.
        IConfiguration configuration = serviceProvider.GetRequiredService<IConfiguration>();
        string? credentialPath = Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS");
        if (string.IsNullOrWhiteSpace(credentialPath))
        {
          credentialPath = configuration["Firebase:CredentialsPath"];  
        }         
        if (string.IsNullOrWhiteSpace(credentialPath))
        {
            credentialPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".credentials", "CarnifallRecovery", "firebase-admin.json");
        }
        
        GoogleCredential credential;
        if (File.Exists(credentialPath))
        {
            credential = CredentialFactory.FromFile<ServiceAccountCredential>(credentialPath).ToGoogleCredential();
        }
        else if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS")) 
                 || !string.IsNullOrWhiteSpace(configuration["Firebase:CredentialsPath"]))
        {
            throw new InvalidOperationException("Configured Firebase credential file was not found.");
        }
        else
        {
            credential = GoogleCredential.GetApplicationDefault();
        }
        
        string? projectId = Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT");

        if (string.IsNullOrWhiteSpace(projectId)
            && credential.UnderlyingCredential is ServiceAccountCredential serviceAccount)
        {
            projectId = serviceAccount.ProjectId;
        }

        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new InvalidOperationException(
                "Set GOOGLE_CLOUD_PROJECT or use a service-account credential containing project_id.");
        }

        FirestoreDbBuilder databaseBuilder = new FirestoreDbBuilder
        {
            ProjectId = projectId,
            GoogleCredential = credential
        };

        return databaseBuilder.Build();
    }
}
