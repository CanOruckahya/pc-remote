plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.pcremote.app"
    compileSdk = 34

    defaultConfig {
        applicationId = "com.pcremote.app"
        minSdk = 26
        targetSdk = 34
        versionCode = 12
        versionName = "2.0.0"
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
            signingConfig = signingConfigs.getByName("debug")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }
}

dependencies {
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
}

val generateVersionAsset = tasks.register("generateVersionAsset") {
    val vCode = android.defaultConfig.versionCode ?: 1
    val vName = android.defaultConfig.versionName ?: "1.0.0"
    val outFile = layout.projectDirectory.file("src/main/assets/app_version.json")
    outputs.file(outFile)
    doLast {
        val f = outFile.asFile
        f.parentFile.mkdirs()
        f.writeText("""{"versionCode":$vCode,"versionName":"$vName"}""")
    }
}

tasks.named("preBuild") {
    dependsOn(generateVersionAsset)
}
