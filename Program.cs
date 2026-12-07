using AIManagement.Api.Repositories;
using AIManagement.Api.services;
using AIManagement.Api.Services;   // delete this line if the compiler says the namespace doesn't exist

// Quiet the camera library's own log lines. These must run before any camera is opened.
Environment.SetEnvironmentVariable("OPENCV_FFMPEG_LOGLEVEL", "-8");
Environment.SetEnvironmentVariable("OPENCV_LOG_LEVEL", "SILENT");

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSignalR();                                   // NEW

// Face recognition
builder.Services.AddSingleton<FaceInferenceService>();
builder.Services.AddSingleton<FaceRepository>();
builder.Services.AddSingleton<RtspFaceRecognitionService>();
builder.Services.AddSingleton<LocalCameraTestService>();
builder.Services.AddSingleton<StreamHub>();
builder.Services.AddSingleton<SnapshotService>();
builder.Services.AddHostedService<SnapshotCleanupService>();
builder.Services.Configure<StickyIdentityOptions>(
    builder.Configuration.GetSection("StickyIdentity"));
builder.Services.AddSingleton<StickyIdentityService>();

// Phone detection
builder.Services.Configure<PhoneDetectionOptions>(
    builder.Configuration.GetSection("PhoneDetection"));
builder.Services.AddSingleton<PhoneDetectionService>();
builder.Services.AddSingleton<PhoneUseService>();
builder.Services.AddSingleton<PhoneSnapshotService>();

// Traffic (Autonox)
builder.Services.Configure<TrafficOptions>(builder.Configuration.GetSection("Traffic"));
builder.Services.AddSingleton<PlateModelsService>();                                  // replaces EngineFactory
builder.Services.AddSingleton<ITrafficBroadcaster, SignalRTrafficBroadcaster>();      // NEW
builder.Services.AddSingleton<TrafficProcessingService>();
builder.Services.AddSingleton<ITrafficProcessingService>(sp => sp.GetRequiredService<TrafficProcessingService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<TrafficProcessingService>());
builder.Services.AddSingleton<TrafficRecordingService>();
builder.Services.AddSingleton<TrafficUploadService>();
builder.Services.AddSingleton<TrafficRenderService>();
builder.Services.AddSingleton<TrafficHourlyTracker>();

// Cameras
builder.Services.AddSingleton<CameraStore>();
builder.Services.AddSingleton<CameraMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CameraMonitor>());

builder.Services.AddCors(o => o.AddPolicy("web", p => p
    .WithOrigins("http://localhost:3000", "http://127.0.0.1:3000")
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));
// NEW: required by SignalR
builder.Services.AddSignalR();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.MapOpenApi();
}

app.UseDefaultFiles();
app.UseStaticFiles();

if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();   // only outside development, so no 307 while testing

app.UseCors("web");

app.UseAuthorization();

app.MapControllers();
app.MapHub<TrafficHub>("/hubs/traffic");


app.Run();