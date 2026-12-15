allprojects {
    repositories {
        google()
        mavenCentral()
    }
}

val newBuildDir: Directory =
    rootProject.layout.buildDirectory
        .dir("../../build")
        .get()
rootProject.layout.buildDirectory.value(newBuildDir)

subprojects {
    val newSubprojectBuildDir: Directory = newBuildDir.dir(project.name)
    project.layout.buildDirectory.value(newSubprojectBuildDir)
}
// بعض المكتبات (flutter_inappwebview_android) لسه على compileSdk 34؛ androidx.core 1.17 محتاجة 36
subprojects {
    afterEvaluate {
        extensions.findByType(com.android.build.gradle.LibraryExtension::class.java)?.apply {
            if ((compileSdk ?: 0) < 36) compileSdk = 36
        }
    }
}
subprojects {
    project.evaluationDependsOn(":app")
}
// flutter_inappwebview_android لسه ما بيشتغلش على AGP 9، فإحنا على AGP 8.13؛
// androidx.core 1.18+ محتاجة AGP 9.1، فبنثبّتها على 1.17.
subprojects {
    configurations.all {
        resolutionStrategy {
            force("androidx.core:core:1.17.0", "androidx.core:core-ktx:1.17.0")
        }
    }
}

tasks.register<Delete>("clean") {
    delete(rootProject.layout.buildDirectory)
}
