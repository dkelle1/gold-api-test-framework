pipeline {
    // Needs an agent with Docker. The default is the controller ('built-in'), which is fine for a
    // single-team setup; with several teams or customer networks set AGENT_LABEL to a dedicated agent.
    agent { label "${params.AGENT_LABEL ?: 'built-in'}" }

    parameters {
        string(name: 'AGENT_LABEL', defaultValue: 'built-in',
               description: 'Label of the Jenkins agent to run on (needs Docker)')
        string(name: 'PROFILE', defaultValue: '',
               description: 'Customer profile (TEST_PROFILE): profiles/<name>.json next to the tests. Empty = the whole service catalog')
        string(name: 'FILTER', defaultValue: '',
               description: 'NUnit filter for the example suite, e.g. TestCategory=OrderService. Empty = all tests')
    }

    environment {
        // Passed to the tests as environment variables, never interpolated into shell commands
        CUSTOMER_PROFILE                 = "${params.PROFILE ?: ''}"
        NUNIT_FILTER                     = "${params.FILTER ?: ''}"
        DOTNET_CLI_TELEMETRY_OPTOUT      = '1'
        DOTNET_NOLOGO                    = '1'
        DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
        // When the SDK container runs as uid 1000 (jenkins), /.dotnet is not writable.
        // Point the CLI home to the writable workspace directory instead.
        DOTNET_CLI_HOME                  = "${WORKSPACE}/.dotnet-home"
        COMPOSE_PROJECT_NAME             = "api-test-${BUILD_NUMBER}"
        // The demo-shop example stack is the system under test (docker compose reads COMPOSE_FILE)
        COMPOSE_FILE                     = 'examples/demo-shop/docker-compose.yml'
        ALLURE_RESULTS_DIR               = 'allure-results'
        TEST_RESULTS_DIR                 = 'TestResults'
        DOTNET_IMAGE                     = 'mcr.microsoft.com/dotnet/sdk:8.0'
    }

    options {
        timeout(time: 30, unit: 'MINUTES')
        timestamps()
        buildDiscarder(logRotator(numToKeepStr: '20'))
    }

    stages {
        stage('Checkout') {
            steps {
                checkout scm
            }
        }

        stage('Restore & Build') {
            agent {
                docker {
                    image "${DOTNET_IMAGE}"
                    reuseNode true
                }
            }
            steps {
                sh 'dotnet restore ApiTestFramework.sln'
                sh 'dotnet build ApiTestFramework.sln -c Release --no-restore'
            }
        }

        stage('Start Services') {
            steps {
                // --wait blocks until all container healthchecks pass (or timeout)
                sh 'docker compose up -d --build --wait'
            }
        }

        stage('Run Tests') {
            agent {
                docker {
                    image "${DOTNET_IMAGE}"
                    // Join the same compose network so service names resolve
                    args  "--network ${COMPOSE_PROJECT_NAME}_default"
                    reuseNode true
                }
            }
            steps {
                sh """
                    mkdir -p ${TEST_RESULTS_DIR}
                    mkdir -p ${ALLURE_RESULTS_DIR}
                    export TEST_Services__AuthService__BaseUrl=http://auth-service:8080
                    export TEST_Services__ProductService__BaseUrl=http://product-service:8080
                    export TEST_Services__OrderService__BaseUrl=http://order-service:8080
                    dotnet test framework/tests/ApiTestFramework.Framework.Tests/ApiTestFramework.Framework.Tests.csproj \\
                        -c Release --no-build \\
                        --logger "trx;LogFileName=framework.trx" \\
                        --results-directory ${TEST_RESULTS_DIR}
                    # the profile applies to the product suite only, not to the framework's own tests
                    if [ -n "\$CUSTOMER_PROFILE" ]; then export TEST_PROFILE="\$CUSTOMER_PROFILE"; fi
                    set --
                    if [ -n "\$NUNIT_FILTER" ]; then set -- --filter "\$NUNIT_FILTER"; fi
                    dotnet test examples/demo-shop/api-tests/DemoShop.Tests/DemoShop.Tests.csproj \\
                        -c Release --no-build "\$@" \\
                        --logger "trx;LogFileName=results.trx" \\
                        --results-directory ${TEST_RESULTS_DIR}
                    # Allure.NUnit 2.12.x writes results relative to the test assembly dir.
                    # Copy them to the workspace-root dir that the Jenkins Allure plugin reads.
                    find examples -path "*/bin/*/allure-results" -type d | while IFS= read -r dir; do
                        cp -r "\$dir"/. ${ALLURE_RESULTS_DIR}/
                    done
                """
            }
        }
    }

    post {
        always {
            // Capture service logs before teardown (useful for debugging)
            sh 'docker compose logs --tail=100 || true'

            // Allure report (Allure.NUnit writes to allure-results/ in workspace root)
            allure([
                includeProperties: false,
                jdk              : '',
                properties       : [],
                reportBuildPolicy: 'ALWAYS',
                results          : [[path: "${ALLURE_RESULTS_DIR}"]]
            ])

            // TRX as JUnit for the trend graph
            junit(
                testResults          : "${TEST_RESULTS_DIR}/*.trx",
                allowEmptyResults    : true,
                skipPublishingChecks : true
            )

            archiveArtifacts artifacts: "${TEST_RESULTS_DIR}/**/*,${ALLURE_RESULTS_DIR}/**/*",
                             allowEmptyArchive: true

            sh 'docker compose down -v || true'
        }

        success {
            echo 'All tests passed!'
        }

        failure {
            echo 'Tests failed — check the Allure report for details.'
        }
    }
}
