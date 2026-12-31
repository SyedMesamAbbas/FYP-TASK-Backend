using HouseofTutorAPI.Models;
using HouseofTutorAPI.Services;
using HouseofTutorAPI.Hubs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

var jwtSettings = builder.Configuration.GetSection("Jwt");

// JWT
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.RequireHttpsMetadata = false;
        options.SaveToken = true;

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,

            ValidIssuer = jwtSettings["Issuer"],
            ValidAudience = jwtSettings["Audience"],

            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(
                    jwtSettings["Key"] ??
                    throw new InvalidOperationException("JWT Key is missing.")
                )
            )
        };

        // SignalR's WebSocket transport sends the JWT as access_token in the
        // query string. Read it only on the chat hub path; regular API calls
        // continue to use the Authorization: Bearer header.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs/chat"))
                    context.Token = accessToken;
                return Task.CompletedTask;
            }
        };
    });

// FILE UPLOAD
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 100 * 1024 * 1024;
    options.ValueLengthLimit = int.MaxValue;
    options.MultipartHeadersLengthLimit = int.MaxValue;
});

// KESTREL
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
    options.Limits.MinRequestBodyDataRate = null;
    options.Limits.MinResponseDataRate = null;
});

builder.WebHost.UseUrls("http://0.0.0.0:5000");
// CONTROLLERS
builder.Services.AddControllers();
builder.Services.AddSignalR();

// SWAGGER
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// DATABASE
builder.Services.AddDbContext<HouseofTutorContext>(options =>
{
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("dbcs")
    );

    options.AddInterceptors(new NotificationPreferenceInterceptor());
});

// CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowReactNative", policy =>
    {
        policy
            .AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader();
    });
});

// SERVICES
builder.Services.AddMemoryCache();

// Limits per visitor for the public verification endpoints only (VerificationController).
// Every other endpoint has no limit, as before.
builder.Services.AddRateLimiter(options =>
{
    void PerMinute(string policy, int requests) => options.AddPolicy(policy, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            policy + context.Connection.RemoteIpAddress,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = requests, Window = TimeSpan.FromMinutes(1) }));
    PerMinute("verify-student", 10);
    PerMinute("verify-courses", 30);

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, ct) =>
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { message = "Too many requests. Please wait a minute and try again." }, ct);
});

builder.Services.AddHttpClient<GeoService>();
builder.Services.AddHttpClient<ITravelTimeService, TravelTimeService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddScoped<CourseLeaveService>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<PerformanceReportService>();
builder.Services.AddScoped<EarningsService>();
builder.Services.AddScoped<AcademicReportBuilder>();
builder.Services.AddScoped<AcademicNotifications>();
builder.Services.AddScoped<StudyPlanService>();
builder.Services.AddScoped<LearningGoalService>();
builder.Services.AddScoped<LessonPlanService>();
builder.Services.AddScoped<LessonReminders>();
builder.Services.AddSingleton<SubmissionStorage>();
builder.Services.AddSingleton<QuestionFileStorage>();
builder.Services.AddSingleton<ProtectedFiles>();
builder.Services.AddHostedService<AcademicReminderService>();
builder.Services.AddHostedService<UpcomingClassNotificationService>();
builder.Services.AddHostedService<TutorRequestQueueService>();
builder.Services.AddHostedService<ClassReminderService>();
builder.Services.AddHostedService<AttendanceAutoAcceptService>();
builder.Services.AddHostedService<TutorPerformanceService>();
builder.Services.AddHostedService<CourseRestrictionService>();

// BUILD
var app = builder.Build();

// wwwroot holds private uploads only: a file is served to a signed link from
// GET /api/Files/link and to nobody else.
app.UseWhen(
    context => context.RequestServices.GetRequiredService<ProtectedFiles>().HasValidLink(context.Request),
    files => files.UseStaticFiles());

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseRouting();

app.UseCors("AllowReactNative");

app.UseAuthentication();
app.UseMiddleware<AccountStatusMiddleware>();
app.UseAuthorization();
app.UseRateLimiter(); // acts only on endpoints with [EnableRateLimiting]

app.MapControllers();
app.MapHub<ChatHub>("/hubs/chat");

await HouseofTutorAPI.Services.Limits.Load(app.Services);
HouseofTutorAPI.Services.ProfilePhotos.Use(app.Services.GetRequiredService<HouseofTutorAPI.Services.ProtectedFiles>());

app.Run();


























































//using HouseofTutorAPI.Models;
//using HouseofTutorAPI.Services;
//using Microsoft.AspNetCore.Authentication.JwtBearer;
//using Microsoft.AspNetCore.Http.Features;
//using Microsoft.AspNetCore.Server.Kestrel.Core;
//using Microsoft.EntityFrameworkCore;
//using Microsoft.IdentityModel.Tokens;
//using System.Text;

//var builder = WebApplication.CreateBuilder(args);

//var jwtSettings = builder.Configuration.GetSection("Jwt");

//// JWT
//builder.Services
//    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//    .AddJwtBearer(options =>
//    {
//        options.RequireHttpsMetadata = false;
//        options.SaveToken = true;

//        options.TokenValidationParameters = new TokenValidationParameters
//        {
//            ValidateIssuer = true,
//            ValidateAudience = true,
//            ValidateLifetime = true,
//            ValidateIssuerSigningKey = true,

//            ValidIssuer = jwtSettings["Issuer"],
//            ValidAudience = jwtSettings["Audience"],

//            IssuerSigningKey = new SymmetricSecurityKey(
//                Encoding.UTF8.GetBytes(
//                    jwtSettings["Key"] ??
//                    throw new InvalidOperationException("JWT Key is missing.")
//                )
//            )
//        };
//    });

//// FILE UPLOAD
//builder.Services.Configure<FormOptions>(options =>
//{
//    options.MultipartBodyLengthLimit = 100 * 1024 * 1024;
//    options.ValueLengthLimit = int.MaxValue;
//    options.MultipartHeadersLengthLimit = int.MaxValue;
//});

//// KESTREL
//builder.WebHost.ConfigureKestrel(options =>
//{
//    options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
//    options.Limits.MinRequestBodyDataRate = null;
//    options.Limits.MinResponseDataRate = null;
//});

//builder.WebHost.UseUrls("http://0.0.0.0:5000");
//// CONTROLLERS
//builder.Services.AddControllers();

//// SWAGGER
//builder.Services.AddEndpointsApiExplorer();
//builder.Services.AddSwaggerGen();

//// DATABASE
//builder.Services.AddDbContext<HouseofTutorContext>(options =>
//{
//    options.UseSqlServer(
//        builder.Configuration.GetConnectionString("dbcs")
//    );
//});

//// CORS
//builder.Services.AddCors(options =>
//{
//    options.AddPolicy("AllowReactNative", policy =>
//    {
//        policy
//            .AllowAnyOrigin()
//            .AllowAnyMethod()
//            .AllowAnyHeader();
//    });
//});

//// SERVICES
//// TravelTimeService requires IMemoryCache; without this registration,
//// ASP.NET cannot construct StudentController and every Student endpoint
//// returns HTTP 500 before its action method runs.
//builder.Services.AddMemoryCache();
//builder.Services.AddHttpClient<ITravelTimeService, TravelTimeService>(client =>
//{
//    client.Timeout = TimeSpan.FromSeconds(10);
//});
//builder.Services.AddHttpClient<GeoService>();
//builder.Services.AddScoped<CourseLeaveService>();
//builder.Services.AddScoped<NotificationService>();
//builder.Services.AddHostedService<UpcomingClassNotificationService>();
//builder.Services.AddHostedService<TutorRequestQueueService>();
//builder.Services.AddHostedService<ClassReminderService>();


//// BUILD
//var app = builder.Build();

//app.UseStaticFiles();

//if (app.Environment.IsDevelopment())
//{
//    app.UseSwagger();
//    app.UseSwaggerUI();
//}

//app.UseRouting();

//app.UseCors("AllowReactNative");

//app.UseAuthentication();
//app.UseMiddleware<AccountStatusMiddleware>();
//app.UseAuthorization();

//app.MapControllers();

//app.Run();

















































////using HouseofTutorAPI.Models;
////using HouseofTutorAPI.Services;
////using Microsoft.AspNetCore.Authentication.JwtBearer;
////using Microsoft.AspNetCore.Http.Features;
////using Microsoft.AspNetCore.Server.Kestrel.Core;
////using Microsoft.EntityFrameworkCore;
////using Microsoft.IdentityModel.Tokens;
////using System.Text;

////var builder = WebApplication.CreateBuilder(args);

////var jwtSettings = builder.Configuration.GetSection("Jwt");

////// JWT
////builder.Services
////    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
////    .AddJwtBearer(options =>
////    {
////        options.RequireHttpsMetadata = false;
////        options.SaveToken = true;

////        options.TokenValidationParameters = new TokenValidationParameters
////        {
////            ValidateIssuer = true,
////            ValidateAudience = true,
////            ValidateLifetime = true,
////            ValidateIssuerSigningKey = true,

////            ValidIssuer = jwtSettings["Issuer"],
////            ValidAudience = jwtSettings["Audience"],

////            IssuerSigningKey = new SymmetricSecurityKey(
////                Encoding.UTF8.GetBytes(
////                    jwtSettings["Key"] ??
////                    throw new InvalidOperationException("JWT Key is missing.")
////                )
////            )
////        };
////    });

////// FILE UPLOAD
////builder.Services.Configure<FormOptions>(options =>
////{
////    options.MultipartBodyLengthLimit = 100 * 1024 * 1024;
////    options.ValueLengthLimit = int.MaxValue;
////    options.MultipartHeadersLengthLimit = int.MaxValue;
////});

////// KESTREL
////builder.WebHost.ConfigureKestrel(options =>
////{
////    options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
////    options.Limits.MinRequestBodyDataRate = null;
////    options.Limits.MinResponseDataRate = null;
////});

////builder.WebHost.UseUrls("http://0.0.0.0:5000");
////// CONTROLLERS
////builder.Services.AddControllers();

////// SWAGGER
////builder.Services.AddEndpointsApiExplorer();
////builder.Services.AddSwaggerGen();

////// DATABASE
////builder.Services.AddDbContext<HouseofTutorContext>(options =>
////{
////    options.UseSqlServer(
////        builder.Configuration.GetConnectionString("dbcs")
////    );
////});

////// CORS
////builder.Services.AddCors(options =>
////{
////    options.AddPolicy("AllowReactNative", policy =>
////    {
////        policy
////            .AllowAnyOrigin()
////            .AllowAnyMethod()
////            .AllowAnyHeader();
////    });
////});

////// SERVICES
////builder.Services.AddHttpClient<GeoService>();
////builder.Services.AddScoped<CourseLeaveService>();
////builder.Services.AddHostedService<TutorRequestQueueService>();
////builder.Services.AddHostedService<ClassReminderService>();

////// BUILD
////var app = builder.Build();

////app.UseStaticFiles();

////if (app.Environment.IsDevelopment())
////{
////    app.UseSwagger();
////    app.UseSwaggerUI();
////}

////app.UseRouting();

////app.UseCors("AllowReactNative");

////app.UseAuthentication();
////app.UseMiddleware<AccountStatusMiddleware>();
////app.UseAuthorization();

////app.MapControllers();

////app.Run();

















































//////using HouseofTutorAPI.Models;
//////using HouseofTutorAPI.Services;
//////using Microsoft.AspNetCore.Authentication.JwtBearer;
//////using Microsoft.AspNetCore.Http.Features;
//////using Microsoft.AspNetCore.Server.Kestrel.Core;
//////using Microsoft.EntityFrameworkCore;
//////using Microsoft.IdentityModel.Tokens;
//////using System.Text;

//////var builder = WebApplication.CreateBuilder(args);

//////var jwtSettings = builder.Configuration.GetSection("Jwt");

//////// JWT
//////builder.Services
//////    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//////    .AddJwtBearer(options =>
//////    {
//////        options.RequireHttpsMetadata = false;
//////        options.SaveToken = true;

//////        options.TokenValidationParameters = new TokenValidationParameters
//////        {
//////            ValidateIssuer = true,
//////            ValidateAudience = true,
//////            ValidateLifetime = true,
//////            ValidateIssuerSigningKey = true,

//////            ValidIssuer = jwtSettings["Issuer"],
//////            ValidAudience = jwtSettings["Audience"],

//////            IssuerSigningKey = new SymmetricSecurityKey(
//////                Encoding.UTF8.GetBytes(
//////                    jwtSettings["Key"] ??
//////                    throw new InvalidOperationException("JWT Key is missing.")
//////                )
//////            )
//////        };
//////    });

//////// FILE UPLOAD
//////builder.Services.Configure<FormOptions>(options =>
//////{
//////    options.MultipartBodyLengthLimit = 100 * 1024 * 1024;
//////    options.ValueLengthLimit = int.MaxValue;
//////    options.MultipartHeadersLengthLimit = int.MaxValue;
//////});

//////// KESTREL
//////builder.WebHost.ConfigureKestrel(options =>
//////{
//////    options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
//////    options.Limits.MinRequestBodyDataRate = null;
//////    options.Limits.MinResponseDataRate = null;
//////});

//////builder.WebHost.UseUrls("http://0.0.0.0:5000");
//////// CONTROLLERS
//////builder.Services.AddControllers();

//////// SWAGGER
//////builder.Services.AddEndpointsApiExplorer();
//////builder.Services.AddSwaggerGen();

//////// DATABASE
//////builder.Services.AddDbContext<HouseofTutorContext>(options =>
//////{
//////    options.UseSqlServer(
//////        builder.Configuration.GetConnectionString("dbcs")
//////    );
//////});

//////// CORS
//////builder.Services.AddCors(options =>
//////{
//////    options.AddPolicy("AllowReactNative", policy =>
//////    {
//////        policy
//////            .AllowAnyOrigin()
//////            .AllowAnyMethod()
//////            .AllowAnyHeader();
//////    });
//////});

//////// SERVICES
//////builder.Services.AddHttpClient<GeoService>();
//////builder.Services.AddHostedService<TutorRequestQueueService>();

//////// BUILD
//////var app = builder.Build();

//////app.UseStaticFiles();

//////if (app.Environment.IsDevelopment())
//////{
//////    app.UseSwagger();
//////    app.UseSwaggerUI();
//////}

//////app.UseRouting();

//////app.UseCors("AllowReactNative");

//////app.UseAuthentication();
//////app.UseMiddleware<AccountStatusMiddleware>();
//////app.UseAuthorization();

//////app.MapControllers();

//////app.Run();



























































////////using HouseofTutorAPI.Models;
////////using HouseofTutorAPI.Services;
////////using Microsoft.AspNetCore.Authentication.JwtBearer;
////////using Microsoft.AspNetCore.Http.Features;
////////using Microsoft.AspNetCore.Server.Kestrel.Core;
////////using Microsoft.EntityFrameworkCore;
////////using Microsoft.IdentityModel.Tokens;
////////using System.Text;

////////var builder = WebApplication.CreateBuilder(args);

////////var jwtSettings = builder.Configuration.GetSection("Jwt");

////////// JWT
////////builder.Services
////////    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
////////    .AddJwtBearer(options =>
////////    {
////////        options.RequireHttpsMetadata = false;
////////        options.SaveToken = true;

////////        options.TokenValidationParameters = new TokenValidationParameters
////////        {
////////            ValidateIssuer = true,
////////            ValidateAudience = true,
////////            ValidateLifetime = true,
////////            ValidateIssuerSigningKey = true,

////////            ValidIssuer = jwtSettings["Issuer"],
////////            ValidAudience = jwtSettings["Audience"],

////////            IssuerSigningKey = new SymmetricSecurityKey(
////////                Encoding.UTF8.GetBytes(
////////                    jwtSettings["Key"] ??
////////                    throw new InvalidOperationException("JWT Key is missing.")
////////                )
////////            )
////////        };
////////    });

////////// FILE UPLOAD
////////builder.Services.Configure<FormOptions>(options =>
////////{
////////    options.MultipartBodyLengthLimit = 100 * 1024 * 1024;
////////    options.ValueLengthLimit = int.MaxValue;
////////    options.MultipartHeadersLengthLimit = int.MaxValue;
////////});

////////// KESTREL
////////builder.WebHost.ConfigureKestrel(options =>
////////{
////////    options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
////////    options.Limits.MinRequestBodyDataRate = null;
////////    options.Limits.MinResponseDataRate = null;
////////});

////////builder.WebHost.UseUrls("http://0.0.0.0:5000");
////////// CONTROLLERS
////////builder.Services.AddControllers();

////////// SWAGGER
////////builder.Services.AddEndpointsApiExplorer();
////////builder.Services.AddSwaggerGen();

////////// DATABASE
////////builder.Services.AddDbContext<HouseofTutorContext>(options =>
////////{
////////    options.UseSqlServer(
////////        builder.Configuration.GetConnectionString("dbcs")
////////    );
////////});

////////// CORS
////////builder.Services.AddCors(options =>
////////{
////////    options.AddPolicy("AllowReactNative", policy =>
////////    {
////////        policy
////////            .AllowAnyOrigin()
////////            .AllowAnyMethod()
////////            .AllowAnyHeader();
////////    });
////////});

////////// SERVICES
////////builder.Services.AddHttpClient<GeoService>();
////////builder.Services.AddHostedService<TutorRequestQueueService>();

////////// BUILD
////////var app = builder.Build();

////////app.UseStaticFiles();

////////if (app.Environment.IsDevelopment())
////////{
////////    app.UseSwagger();
////////    app.UseSwaggerUI();
////////}

////////app.UseRouting();

////////app.UseCors("AllowReactNative");

////////app.UseAuthentication();
////////app.UseAuthorization();

////////app.MapControllers();

////////app.Run();














//////////using HouseofTutorAPI.Models;
//////////using Microsoft.EntityFrameworkCore;

//////////using Microsoft.AspNetCore.Authentication.JwtBearer;
//////////using Microsoft.IdentityModel.Tokens;
//////////using System.Text;

//////////var builder = WebApplication.CreateBuilder(args);

//////////var jwtSettings = builder.Configuration.GetSection("Jwt");

//////////// -------------------------
//////////// JWT Authentication
//////////// -------------------------
//////////builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//////////    .AddJwtBearer(options =>
//////////    {
//////////        options.RequireHttpsMetadata = false;
//////////        options.SaveToken = true;

//////////        options.TokenValidationParameters = new TokenValidationParameters
//////////        {
//////////            ValidateIssuer = true,
//////////            ValidateAudience = true,
//////////            ValidateLifetime = true,
//////////            ValidateIssuerSigningKey = true,

//////////            ValidIssuer = jwtSettings["Issuer"],
//////////            ValidAudience = jwtSettings["Audience"],
//////////            IssuerSigningKey = new SymmetricSecurityKey(
//////////                Encoding.UTF8.GetBytes(jwtSettings["Key"])
//////////            )
//////////        };
//////////    });

//////////// -------------------------
//////////// 1️⃣ Add services to the container
//////////// -------------------------
//////////builder.Services.AddControllers();

//////////// Swagger
//////////builder.Services.AddEndpointsApiExplorer();
//////////builder.Services.AddSwaggerGen();

//////////// -------------------------
//////////// 2️⃣ Add DbContext
//////////// -------------------------
//////////builder.Services.AddDbContext<HouseofTutorContext>(options =>
//////////    options.UseSqlServer(builder.Configuration.GetConnectionString("dbcs"))
//////////);

//////////builder.Services.AddHttpClient<GeoService>();

//////////// -------------------------
//////////// 3️⃣ CORS (React Native)
//////////// -------------------------
//////////builder.Services.AddCors(options =>
//////////{
//////////    options.AddPolicy("AllowReactNative",
//////////        policy =>
//////////        {
//////////            policy.AllowAnyOrigin()
//////////                  .AllowAnyMethod()
//////////                  .AllowAnyHeader();
//////////        });
//////////});

//////////// Load appsettings
//////////builder.Configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);

//////////// -------------------------
//////////// 4️⃣ Build app
//////////// -------------------------
//////////var app = builder.Build();

//////////// -------------------------
//////////// 5️⃣ Middleware pipeline
//////////// -------------------------
//////////if (app.Environment.IsDevelopment())
//////////{
//////////    app.UseSwagger();
//////////    app.UseSwaggerUI();
//////////}

//////////app.UseHttpsRedirection();

//////////// ✅ Use CORS
//////////app.UseCors("AllowReactNative");

//////////app.UseAuthentication();
//////////app.UseAuthorization();

//////////app.MapControllers();

//////////// -------------------------
//////////app.Run();




























////////////using HouseofTutorAPI.Models;
////////////using HouseofTutorAPI.Services;
////////////using Microsoft.EntityFrameworkCore;

////////////using Microsoft.AspNetCore.Authentication.JwtBearer;
////////////using Microsoft.IdentityModel.Tokens;
////////////using System.Text;

////////////var builder = WebApplication.CreateBuilder(args);
////////////var jwtSettings = builder.Configuration.GetSection("Jwt");

////////////builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
////////////    .AddJwtBearer(options =>
////////////    {
////////////        options.RequireHttpsMetadata = false;
////////////        options.SaveToken = true;

////////////        options.TokenValidationParameters = new TokenValidationParameters
////////////        {
////////////            ValidateIssuer = true,
////////////            ValidateAudience = true,
////////////            ValidateLifetime = true,
////////////            ValidateIssuerSigningKey = true,

////////////            ValidIssuer = jwtSettings["Issuer"],
////////////            ValidAudience = jwtSettings["Audience"],
////////////            IssuerSigningKey = new SymmetricSecurityKey(
////////////                Encoding.UTF8.GetBytes(jwtSettings["Key"])
////////////            )
////////////        };
////////////    });

////////////// -------------------------
////////////// 1️⃣ Add services to the container
////////////// -------------------------
////////////builder.Services.AddControllers();

////////////// Swagger
////////////builder.Services.AddEndpointsApiExplorer();
////////////builder.Services.AddSwaggerGen();

////////////// -------------------------
////////////// 2️⃣ Add DbContext
////////////// -------------------------
////////////builder.Services.AddDbContext<HouseofTutorContext>(options =>
////////////    options.UseSqlServer(builder.Configuration.GetConnectionString("dbcs"))
////////////);

////////////// -------------------------
////////////// 3️⃣ ✅ ADD CORS (IMPORTANT)
////////////// -------------------------
////////////builder.Services.AddCors(options =>
////////////{
////////////    options.AddPolicy("AllowReactNative",
////////////        policy =>
////////////        {
////////////            policy.AllowAnyOrigin()   // allow mobile app
////////////                  .AllowAnyMethod()
////////////                  .AllowAnyHeader();
////////////        });
////////////});
////////////builder.Configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
////////////// -------------------------
////////////// 4️⃣ Google Geocoding Service
////////////// -------------------------
////////////builder.Services.AddHttpClient<GeocodingService>();
////////////builder.Services.AddHttpClient<GeoService>();

////////////// -------------------------
////////////// 5️⃣ Build app
////////////// -------------------------
////////////var app = builder.Build();

////////////// -------------------------
////////////// 6️⃣ Middleware pipeline
////////////// -------------------------
////////////if (app.Environment.IsDevelopment())
////////////{
////////////    app.UseSwagger();
////////////    app.UseSwaggerUI();
////////////}

////////////app.UseHttpsRedirection();

////////////// ✅ USE CORS HERE
////////////app.UseCors("AllowReactNative");
////////////app.UseAuthentication();
////////////app.UseAuthorization();

////////////app.MapControllers();

////////////// -------------------------
////////////app.Run();